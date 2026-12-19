using System.Text.Json;

namespace Kelpie;

public sealed record TodoItem(string Id, string Text, string Status);

public sealed class TodoBoard
{
    private readonly object sync = new();
    private readonly List<TodoItem> items = [];
    public IReadOnlyList<TodoItem> Snapshot { get { lock (sync) return items.ToArray(); } }
    internal void Replace(TodoItem[] snapshot)
    {
        lock (sync) { items.Clear(); items.AddRange(snapshot); }
    }
    internal void Clear() { lock (sync) items.Clear(); }
    internal Result Apply(ReadCall call, Action<Activity>? report)
    {
        lock (sync)
        {
            if (call.Resource != "list")
            {
                using var json = JsonDocument.Parse(call.Resource);
                var root = json.RootElement;
                var action = root.GetProperty("action").GetString();
                var id = root.TryGetProperty("id", out var key) ? key.GetString() : null;
                int index = items.FindIndex(x => x.Id == id);
                if (action == "add" && items.Count < 200 && index < 0 &&
                    root.GetProperty("text").GetString() is { Length: > 0 and <= 1024 } text &&
                    !string.IsNullOrWhiteSpace(text))
                    items.Add(new(string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N") : id, text, "pending"));
                else if (action == "update" && index >= 0 && root.GetProperty("status").GetString()
                        is string status && status is "pending" or "in_progress" or "completed" or "cancelled")
                    items[index] = items[index] with { Status = status };
                else if (action != "list") return new(call.Id, false, "Invalid TODO update.");
                if (action != "list") report?.Invoke(new("todo_update", JsonSerializer.Serialize(items)));
            }
            return new(call.Id, true, JsonSerializer.Serialize(items));
        }
    }
}
