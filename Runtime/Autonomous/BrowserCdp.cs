using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kelpie.Runtime.Autonomous;

public sealed class CdpBrowserAdapter : IControlAdapter
{
    private const int TreeLimit = 1_500_000;
    private const int ScreenshotLimit = 4_000_000;
    private const int ElementLimit = 160;
    private static readonly FrozenSet<ControlVerb> Verbs =
        new[] { ControlVerb.Activate, ControlVerb.Fill, ControlVerb.Focus }.ToFrozenSet();
    private static readonly FrozenSet<string> ActivationRoles = new[]
    {
        "button", "link", "checkbox", "radio", "switch", "tab", "menuitem", "menuitemcheckbox", "menuitemradio", "option"
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly Uri endpoint;
    private readonly string target;
    private readonly bool allowScreenshot;
    private readonly SemaphoreSlim gate = new(1);
    private Map? current;

    public CdpBrowserAdapter(Uri pageEndpoint, string targetId, bool allowScreenshot = false)
    {
        ArgumentNullException.ThrowIfNull(pageEndpoint);
        ArgumentException.ThrowIfNullOrEmpty(targetId);
        if (targetId.Length > 100 || targetId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) ||
            !pageEndpoint.IsAbsoluteUri || pageEndpoint.Scheme != "ws" ||
            !IPAddress.TryParse(pageEndpoint.IdnHost, out var address) ||
            !(address.Equals(IPAddress.Loopback) || address.Equals(IPAddress.IPv6Loopback)) ||
            pageEndpoint.Port is <= 0 or > 65535 ||
            pageEndpoint.UserInfo.Length > 0 || pageEndpoint.Query.Length > 0 || pageEndpoint.Fragment.Length > 0 ||
            pageEndpoint.AbsolutePath != "/devtools/page/" + targetId)
            throw new ArgumentException("Expected an explicitly attached, loopback page CDP endpoint and its matching target ID.");
        endpoint = pageEndpoint;
        target = targetId;
        this.allowScreenshot = allowScreenshot;
    }

    public IReadOnlySet<ControlVerb> SupportedActions => Verbs;
    public bool CanCapture => allowScreenshot;

    public async Task<SurfaceObservation> ObserveAsync(CancellationToken token)
    {
        using var deadline = Deadline(token);
        var stop = deadline.Token;
        await gate.WaitAsync(stop);
        try
        {
            current = null;
            using var channel = await OpenAsync(stop);
            var page = await ReadDocumentAsync(channel, stop);
            var entries = await ReadElementsAsync(channel, page, stop);
            if (await ReadDocumentAsync(channel, stop) != page)
                throw new IOException("The attached browser document changed during observation.");
            var revision = Guid.NewGuid().ToString("N");
            var context = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{target}\n{page.Frame}\n{page.Loader}\n{page.Url}")));
            Dictionary<string, Entry> references = new(StringComparer.Ordinal);
            List<ControlElement> controls = [];
            foreach (var entry in entries.OrderByDescending(entry => entry.Actions.Length > 0).Take(ElementLimit))
            {
                var key = context + "\n" + entry.BackendId.ToString(CultureInfo.InvariantCulture);
                var id = "e-" + Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(key)));
                references.Add(id, entry);
                controls.Add(new(id, entry.Role, entry.Name, [.. entry.Actions], entry.Focused, entry.Enabled));
            }
            var map = new Map(revision, page, references);
            stop.ThrowIfCancellationRequested();
            current = map;
            var title = entries.FirstOrDefault(entry => entry.Role is "RootWebArea" or "WebArea")?.Name;
            return new(revision, [.. controls], title is { Length: > 0 } ? title : null, context);
        }
        finally { gate.Release(); }
    }

    public async Task ActAsync(SurfaceAction action, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!Verbs.Contains(action.Verb) ||
            (action.Verb == ControlVerb.Fill
                ? action.Text == null || action.Text.Length > 2000 ||
                    action.Text.Any(c => char.IsControl(c) && c is not ('\n' or '\t'))
                : action.Text != null))
            throw new ArgumentException("Invalid browser action or text.");
        using var deadline = Deadline(token);
        var stop = deadline.Token;
        await gate.WaitAsync(stop);
        try
        {
            if (current is not { } map || map.Revision != action.Revision ||
                !map.Entries.TryGetValue(action.ElementId, out var requested) ||
                !requested.Actions.Contains(action.Verb))
                throw new IOException("Browser action requires an eligible element from the current observation.");
            current = null;
            using var channel = await OpenAsync(stop);
            var page = await ReadDocumentAsync(channel, stop);
            if (page != map.Page)
                throw new IOException("The attached browser document changed. Observe it again.");
            var entries = await ReadElementsAsync(channel, page, stop);
            var verified = entries.FirstOrDefault(entry => entry.BackendId == requested.BackendId);
            if (verified == null || verified.OriginalRole != requested.OriginalRole || verified.OriginalName != requested.OriginalName ||
                !verified.Actions.Contains(action.Verb))
                throw new IOException("The observed browser element changed. Observe it again.");

            var world = await channel.SendAsync("Page.createIsolatedWorld",
                new { frameId = page.Frame, worldName = "kelpie-control" }, TreeLimit, stop);
            if (!Integer(world, "executionContextId", out var context) || context <= 0 ||
                await ReadDocumentAsync(channel, stop) != page)
                throw new IOException("The attached browser execution context is unavailable.");

            var resolved = await channel.SendAsync("DOM.resolveNode",
                new { backendNodeId = verified.BackendId, executionContextId = context }, TreeLimit, stop);
            if (!resolved.TryGetProperty("object", out var node) ||
                String(node, "objectId") is not { Length: > 0 and <= 512 } objectId ||
                String(node, "subtype") != "node")
                throw new IOException("The observed browser element cannot be resolved.");

            stop.ThrowIfCancellationRequested();
            var result = await channel.SendAsync("Runtime.callFunctionOn", new
            {
                objectId,
                functionDeclaration = SemanticAction,
                arguments = new object[]
                {
                    new { value = action.Verb switch
                    {
                        ControlVerb.Activate => "activate", ControlVerb.Fill => "fill", ControlVerb.Focus => "focus",
                        _ => throw new InvalidOperationException()
                    } },
                    new { value = action.Text }
                },
                returnByValue = true,
                userGesture = false
            }, TreeLimit, stop);
            if (result.TryGetProperty("exceptionDetails", out _) ||
                !result.TryGetProperty("result", out var outcome) || !True(outcome, "value"))
                throw new IOException("The browser element no longer permits the requested action.");
        }
        finally { gate.Release(); }
    }

    public async Task<ControlScreenshot> CaptureAsync(CancellationToken token)
    {
        if (!CanCapture) throw new InvalidOperationException("Browser capture is not authorized.");
        using var deadline = Deadline(token);
        var stop = deadline.Token;
        await gate.WaitAsync(stop);
        try
        {
            using var channel = await OpenAsync(stop);
            var page = await ReadDocumentAsync(channel, stop);
            var result = await channel.SendAsync("Page.captureScreenshot",
                new { format = "png", fromSurface = true, captureBeyondViewport = false },
                (ScreenshotLimit + 2) / 3 * 4 + 4096, stop);
            if (String(result, "data") is not { } data || data.Length > (ScreenshotLimit + 2) / 3 * 4 ||
                await ReadDocumentAsync(channel, stop) != page)
                throw new IOException("The attached browser screenshot is unavailable.");
            byte[] bytes;
            try { bytes = Convert.FromBase64String(data); }
            catch (FormatException) { throw new IOException("Invalid browser screenshot."); }
            if (bytes.Length is < 24 or > ScreenshotLimit || !HasPngHeader(bytes))
                throw new IOException("Invalid browser screenshot.");
            return new("image/png", bytes);
        }
        finally { gate.Release(); }
    }

    private static bool HasPngHeader(ReadOnlySpan<byte> image) =>
        image.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) && image[12..16].SequenceEqual("IHDR"u8);

    private async Task<Channel> OpenAsync(CancellationToken token)
    {
        var channel = new Channel();
        try
        {
            await channel.ConnectAsync(endpoint, token);
            var response = await channel.SendAsync("Target.getTargetInfo", null, TreeLimit, token);
            if (!response.TryGetProperty("targetInfo", out var info) ||
                String(info, "targetId") != target || String(info, "type") is not ("page" or "webview") ||
                !IsWebUrl(String(info, "url")))
                throw new IOException("The connected browser is not the authorized attached page.");
            return channel;
        }
        catch
        {
            channel.Dispose();
            throw;
        }
    }

    private static async Task<Document> ReadDocumentAsync(Channel channel, CancellationToken token)
    {
        var response = await channel.SendAsync("Page.getFrameTree", null, TreeLimit, token);
        if (!response.TryGetProperty("frameTree", out var tree) || tree.ValueKind != JsonValueKind.Object ||
            !tree.TryGetProperty("frame", out var root) || root.ValueKind != JsonValueKind.Object ||
            root.TryGetProperty("parentId", out _) || String(root, "id") is not { Length: > 0 and <= 128 } frame ||
            String(root, "loaderId") is not { Length: > 0 and <= 128 } loader ||
            String(root, "url") is not { Length: <= 8192 } url || !IsWebUrl(url))
            throw new IOException("The attached browser does not expose a supported top-level web document.");
        return new(frame, loader, url);
    }

    private static bool IsWebUrl(string? value) =>
        value is { Length: > 0 and <= 8192 } && Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" && !string.IsNullOrEmpty(uri.Host) && uri.UserInfo.Length == 0;

    private static async Task<Entry[]> ReadElementsAsync(Channel channel, Document page, CancellationToken token)
    {
        var response = await channel.SendAsync("Accessibility.getFullAXTree", new { frameId = page.Frame }, TreeLimit, token);
        if (!response.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array ||
            nodes.GetArrayLength() > 10000)
            throw new IOException("The attached browser accessibility tree is unavailable or exceeds limits.");

        List<Entry> result = [];
        HashSet<long> seen = [];
        HashSet<long> ambiguous = [];
        foreach (var node in nodes.EnumerateArray())
        {
            if (True(node, "ignored") ||
                String(node, "frameId") is string frame && frame != page.Frame ||
                !Integer(node, "backendDOMNodeId", out var backend) || backend <= 0 ||
                !node.TryGetProperty("role", out var roleData) || String(roleData, "value") is not { Length: > 0 } role)
                continue;
            if (!seen.Add(backend))
            {
                ambiguous.Add(backend);
                continue;
            }
            string name = node.TryGetProperty("name", out var nameData) ? String(nameData, "value") ?? "" : "";
            if (name.Length > 4096) continue;
            bool disabled = Property(node, "disabled"), focused = Property(node, "focused");
            bool editable = !Property(node, "readonly") && (role is "textbox" or "searchbox");
            List<ControlVerb> actions = [];
            if (!disabled)
            {
                if (ActivationRoles.Contains(role)) actions.Add(ControlVerb.Activate);
                if (editable) actions.Add(ControlVerb.Fill);
                if (Property(node, "focusable") || focused || actions.Count > 0) actions.Add(ControlVerb.Focus);
            }
            var safeRole = Display(role, 48);
            if (safeRole.Length == 0) continue;
            result.Add(new(backend, safeRole, Display(name, 200), role, name, [.. actions], focused, !disabled));
        }
        return result.Where(entry => !ambiguous.Contains(entry.BackendId)).ToArray();
    }

    private static bool Property(JsonElement node, string name)
    {
        if (node.TryGetProperty("properties", out var properties) && properties.ValueKind == JsonValueKind.Array)
            foreach (var property in properties.EnumerateArray())
                if (String(property, "name") == name &&
                    property.TryGetProperty("value", out var value) && True(value, "value")) return true;
        return false;
    }

    private static string Display(string value, int maximum)
    {
        var clean = string.Concat(value.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format));
        return clean.Length <= maximum ? clean : clean[..(char.IsHighSurrogate(clean[maximum - 1]) ? maximum - 1 : maximum)];
    }

    private static string? String(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var field) &&
        field.ValueKind == JsonValueKind.String ? field.GetString() : null;

    private static bool True(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var field) &&
        field.ValueKind == JsonValueKind.True;

    private static bool Integer(JsonElement item, string key, out long value)
    {
        value = 0;
        return item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var field) &&
            field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out value);
    }

    private static CancellationTokenSource Deadline(CancellationToken token)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(token);
        source.CancelAfter(TimeSpan.FromSeconds(8));
        return source;
    }

    private sealed record Document(string Frame, string Loader, string Url);
    private sealed record Map(string Revision, Document Page, Dictionary<string, Entry> Entries);
    private sealed record Entry(long BackendId, string Role, string Name, string OriginalRole, string OriginalName,
        ControlVerb[] Actions, bool Focused, bool Enabled);

    private sealed class Channel : IDisposable
    {
        private static readonly HttpMessageInvoker Transport = new(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false
        });
        private readonly ClientWebSocket socket = new();
        private int next;

        internal async Task ConnectAsync(Uri address, CancellationToken token)
        {
            try { await socket.ConnectAsync(address, Transport, token); }
            catch (WebSocketException) { throw new IOException("The authorized browser transport is unavailable."); }
        }

        internal async Task<JsonElement> SendAsync(string method, object? arguments, int limit, CancellationToken token)
        {
            try
            {
                var id = ++next;
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = arguments ?? new {} });
                await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, token);
                byte[] received = new byte[8192];
                for (int eventCount = 0; eventCount < 128; eventCount++)
                {
                    using var message = new MemoryStream();
                    ValueWebSocketReceiveResult frame;
                    do
                    {
                        frame = await socket.ReceiveAsync(received.AsMemory(), token);
                        if (frame.MessageType != WebSocketMessageType.Text || message.Length + frame.Count > limit)
                            throw new IOException("The attached browser returned an invalid or oversized protocol frame.");
                        message.Write(received, 0, frame.Count);
                    } while (!frame.EndOfMessage);
                    using var content = JsonDocument.Parse(message.GetBuffer().AsMemory(0, checked((int)message.Length)));
                    var response = content.RootElement;
                    if (!Integer(response, "id", out var receivedId))
                    {
                        if (String(response, "method") is { Length: > 0 }) continue;
                        throw new IOException("The attached browser returned an invalid protocol message.");
                    }
                    if (receivedId != id || response.TryGetProperty("sessionId", out _) ||
                        response.TryGetProperty("error", out _) ||
                        !response.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.Object)
                        throw new IOException("The attached browser could not complete the requested protocol operation.");
                    return result.Clone();
                }
                throw new IOException("The attached browser exceeded the protocol event limit.");
            }
            catch (WebSocketException) { throw new IOException("The attached browser transport closed."); }
            catch (JsonException) { throw new IOException("The attached browser returned invalid protocol JSON."); }
        }

        public void Dispose() => socket.Dispose();
    }

    private const string SemanticAction = """
        function(action, text) {
          const node = this;
          if (!(node instanceof HTMLElement) || !node.isConnected || node.ownerDocument !== document ||
              node.getRootNode() !== document ||
              node.closest('[inert], [aria-disabled="true"], [aria-hidden="true"]') ||
              node.matches(':disabled') ||
              (node instanceof HTMLInputElement && ['file', 'password', 'hidden'].includes(node.type)) ||
              node.matches('object, embed, iframe, frame')) return false;
          const style = getComputedStyle(node);
          const box = node.getBoundingClientRect();
          if (style.display === 'none' || style.visibility !== 'visible' || !box.width || !box.height) return false;
          if (action === 'focus') {
            HTMLElement.prototype.focus.call(node, {preventScroll: true});
            return document.activeElement === node;
          }
          if (action === 'activate') {
            const x = box.x + box.width / 2;
            const y = box.y + box.height / 2;
            const hit = document.elementFromPoint(x, y);
            if (!hit || !(hit === node || node.contains(hit))) return false;
            const link = node.closest('a, area');
            if (link && (link.hasAttribute('download') || (link.target && link.target !== '_self') ||
                (link.hasAttribute('href') && !['http:', 'https:'].includes(link.protocol)))) return false;
            const form = node.form;
            if (form && ((form.target && form.target !== '_self') ||
                (node.formTarget && node.formTarget !== '_self') ||
                (form.action && !['http:', 'https:'].includes(new URL(form.action).protocol)) ||
                (node.hasAttribute('formaction') && !['http:', 'https:'].includes(new URL(node.formAction).protocol))))
              return false;
            HTMLElement.prototype.click.call(node);
            return true;
          }
          if (action !== 'fill' || typeof text !== 'string' || node.readOnly ||
              (node.maxLength >= 0 && text.length > node.maxLength) ||
              /(?:password|one-time-code|cc-)/i.test(node.autocomplete || '')) return false;
          const input = node instanceof HTMLInputElement && ['text','search','email','url','tel'].includes(node.type);
          const textarea = node instanceof HTMLTextAreaElement;
          if ((!input && !textarea) || (input && /[\r\n]/.test(text))) return false;
          if (input && ['email','url'].includes(node.type) && text !== text.trim()) return false;
          const base = input ? HTMLInputElement.prototype : HTMLTextAreaElement.prototype;
          Object.getOwnPropertyDescriptor(base, 'value').set.call(node, text);
          node.dispatchEvent(new Event('input', {bubbles: true, composed: true}));
          node.dispatchEvent(new Event('change', {bubbles: true}));
          return true;
        }
        """;
}
