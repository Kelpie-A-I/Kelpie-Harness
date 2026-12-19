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
    private const string ServerHash = "986a28507e102befd988dea0c351f04ae808a79dad4f491174453bef0e4b647c";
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
                if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                    throw new PlatformNotSupportedException("Managed installation requires Linux x64.");
                Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                progress("Preparing llama.cpp " + Version);
                var archive = await DownloadAsync(
                    $"https://github.com/ggml-org/llama.cpp/releases/download/{Version}/llama-{Version}-bin-ubuntu-x64.tar.gz",
                    ServerHash, token);
                var runtime = Directory.CreateTempSubdirectory("kelpie-");
                runtimePath = runtime.FullName;
                await using (var gzip = new GZipStream(File.OpenRead(archive), CompressionMode.Decompress))
                    await TarFile.ExtractToDirectoryAsync(gzip, runtimePath, false, token);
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
                var start = new ProcessStartInfo(Path.Combine(runtimePath, "llama-" + Version, "llama-server"))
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
            return Installed = new(new Chat(inference, endpoint, Model), true);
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
