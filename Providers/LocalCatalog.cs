using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Kelpie.Providers;

// Only artifacts pinned by the application release can become executable.
public sealed class LocalCatalog(HttpClient client, string directory) : IDisposable
{
    public const string Model = "Qwen3-0.6B-Q8_0";
    private const string Version = "b13525";
    private const string ModelHash = "9465e63a22add5354d9bb4b99e90117043c7124007664907259bd16d043bb031";
    private readonly SemaphoreSlim gate = new(1);
    private readonly HttpClient inference = new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
    private Process? process;
    private Uri? managed;
    public ModelProfile? Installed { get; private set; }

    private async Task<string> DownloadAsync(string url, string hash, CancellationToken token)
    {
        var path = Path.Combine(directory, hash);
        async Task<bool> Verified(string file)
        {
            await using var stream = File.OpenRead(file);
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token)) == hash;
        }
        if (File.Exists(path) && await Verified(path)) return path;
        var temp = path + Guid.NewGuid().ToString("N");
        try
        {
            await using (var source = await client.GetStreamAsync(url, token))
            await using (var destination = File.Create(temp))
                await source.CopyToAsync(destination, token);
            if (!await Verified(temp)) throw new InvalidDataException("Download checksum mismatch.");
            File.Move(temp, path, true);
            return path;
        }
        finally { File.Delete(temp); }
    }

    private async Task<bool> ReadyAsync(Uri root, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var json = await inference.GetFromJsonAsync<JsonDocument>(new Uri(root, "v1/models"), timeout.Token);
            return json!.RootElement.GetProperty("data").EnumerateArray()
                .Any(item => item.GetProperty("id").GetString() == Model);
        }
        catch (Exception e) when (!token.IsCancellationRequested && e is HttpRequestException
            or OperationCanceledException or JsonException or KeyNotFoundException) { return false; }
    }

    public async Task<ModelProfile> InstallAsync(Action<string> progress, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            progress("Detecting local service");
            var root = managed ?? new Uri("http://127.0.0.1:8080/");
            if (!await ReadyAsync(root, token))
            {
                Stop();
                var os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" :
                    OperatingSystem.IsLinux() ? "linux" : "";
                var (artifact, hash) = (os, RuntimeInformation.ProcessArchitecture) switch
                {
                    ("linux", Architecture.X64) => ("ubuntu-x64.tar.gz", "986a28507e102befd988dea0c351f04ae808a79dad4f491174453bef0e4b647c"),
                    ("linux", Architecture.Arm64) => ("ubuntu-arm64.tar.gz", "f4e4a3d0639ab89f0900d3a1160738810668dc01d5c25df5ceb2cca2a8e8bdf2"),
                    ("osx", Architecture.Arm64) => ("macos-arm64.tar.gz", "350bab8000f30b204214ea9121a5b5c8b380ee8f31f18df555b4807cb5f93f8b"),
                    ("win", Architecture.X64) => ("win-cpu-x64.zip", "efbf88ad0acd55fb7c34109fd4a0cf3b29c7b68aa9da56e6943f53456c8185a2"),
                    ("win", Architecture.Arm64) => ("win-cpu-arm64.zip", "f9f1155d167417eb48e7d6d2622f135e2686166d925cba2acff6cc1792d1600f"),
                    _ => throw new PlatformNotSupportedException("Start a compatible local server on port 8080.")
                };
                if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
                else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                progress("Preparing llama.cpp " + Version);
                var archive = await DownloadAsync(
                    $"https://github.com/ggml-org/llama.cpp/releases/download/{Version}/llama-{Version}-bin-{artifact}",
                    hash, token);
                runtimePath = Directory.CreateTempSubdirectory("kelpie-").FullName;
                if (artifact.EndsWith(".zip", StringComparison.Ordinal))
                    await ZipFile.ExtractToDirectoryAsync(archive, runtimePath, token);
                else
                {
                    await using var gzip = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress);
                    await TarFile.ExtractToDirectoryAsync(gzip, runtimePath, false, token);
                }
                var executable = Directory.EnumerateFiles(runtimePath,
                    OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server", SearchOption.AllDirectories).Single();
                progress("Verifying " + Model);
                var file = await DownloadAsync($"https://huggingface.co/Qwen/Qwen3-0.6B-GGUF/resolve/main/{Model}.gguf",
                    ModelHash, token);

                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                listener.Stop();
                managed = root = new Uri($"http://127.0.0.1:{port}/");
                var credential = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                var credentialPath = Path.Combine(runtimePath, "key");
                await File.WriteAllTextAsync(credentialPath, credential, token);
                inference.DefaultRequestHeaders.Authorization = new("Bearer", credential);
                var start = new ProcessStartInfo(executable)
                {
                    UseShellExecute = false, WorkingDirectory = runtimePath,
                    ArgumentList = { "-m", file, "--alias", Model, "--host", "127.0.0.1",
                        "--port", port.ToString(), "--api-key-file", credentialPath, "--offline", "--no-webui", "--reasoning", "off",
                        "--jinja", "--ctx-size", "4096", "--parallel", "1", "--threads", "4" }
                };
                start.Environment.Clear();
                process = Process.Start(start) ?? throw new IOException("Server startup failed.");
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
                startup.CancelAfter(TimeSpan.FromMinutes(2));
                while (!await ReadyAsync(root, startup.Token))
                {
                    if (process.HasExited) throw new IOException("Local service exited.");
                    await Task.Delay(250, startup.Token);
                }
            }
            progress("Checking inference");
            var endpoint = new Uri(root, "v1/chat/completions");
            using var probe = await inference.PostAsJsonAsync(endpoint, new
            {
                model = Model, messages = new[] { new { role = "user", content = "Say hello." } },
                max_tokens = 16
            }, token);
            probe.EnsureSuccessStatusCode();
            using var result = await probe.Content.ReadFromJsonAsync<JsonDocument>(token);
            if (string.IsNullOrWhiteSpace(result!.RootElement.GetProperty("choices")[0]
                .GetProperty("message").GetProperty("content").GetString()))
                throw new IOException("No model output.");
            return Installed = new(new Chat(inference, endpoint, Model, includeUsage: managed != null), true)
                { Cache = new(managed == null ? CacheStrategy.ProviderManaged : CacheStrategy.Local) };
        }
        catch { Stop(); throw; }
        finally { gate.Release(); }
    }

    private string? runtimePath;
    private void Stop()
    {
        inference.DefaultRequestHeaders.Authorization = null;
        Installed = null;
        managed = null;
        if (process is { HasExited: false }) { process.Kill(true); process.WaitForExit(); }
        process?.Dispose();
        process = null;
        if (runtimePath != null) Directory.Delete(runtimePath, true);
        runtimePath = null;
    }
    public void Dispose() { Stop(); inference.Dispose(); }
}
