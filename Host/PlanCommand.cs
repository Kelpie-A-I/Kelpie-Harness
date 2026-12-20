using Kelpie.Providers;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

internal static class PlanCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 2 || args[0] is not ("--chatgpt-login" or "--chatgpt-models" or "--chatgpt-logout"))
        {
            Console.Error.WriteLine("Use --chatgpt-login, --chatgpt-models or --chatgpt-logout with an account alias.");
            return 2;
        }
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var token = timeout.Token;
        try
        {
            var account = ChatGptAccount.Open(http, args[1]);
            if (args[0] == "--chatgpt-logout")
            {
                await account.LogoutAsync(token);
                Console.WriteLine("Signed out.");
                return 0;
            }
            if (args[0] == "--chatgpt-login")
            {
                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start(4);
                var callback = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/auth/callback");
                await account.LoginAsync(callback, async (authorization, ct) =>
                {
                    Console.WriteLine("Continue with ChatGPT in the browser on this device.");
                    using var browser = Process.Start(new ProcessStartInfo(authorization.AbsoluteUri) { UseShellExecute = true });
                    using var socket = await listener.AcceptTcpClientAsync(ct);
                    await using var stream = socket.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    var line = await reader.ReadLineAsync(ct);
                    if (line == null || line.Length > 16384 || line.Split(' ') is not ["GET", var path, "HTTP/1.1"] ||
                        !path.StartsWith("/auth/callback?", StringComparison.Ordinal))
                        throw new InvalidDataException();
                    string? host = null;
                    for (int i = 0; i < 64; i++)
                    {
                        string header = await reader.ReadLineAsync(ct) ?? throw new InvalidDataException();
                        if (header.Length == 0) break;
                        if (header.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)) host = header[5..].Trim();
                    }
                    if (host != callback.Authority) throw new InvalidDataException();
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nCache-Control: no-store\r\nConnection: close\r\n\r\nReturn to Kelpie Harness to check the sign-in result."), ct);
                    return new Uri(callback, path);
                }, token);
                listener.Stop();
                Console.WriteLine("Connected. Manage access and usage in ChatGPT Settings.");
            }
            foreach (var model in await account.ModelsAsync(token)) Console.WriteLine(model);
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"ChatGPT command failed ({e.GetType().Name}). Check the private store, permissions, network and account eligibility.");
            return 1;
        }
    }
}
