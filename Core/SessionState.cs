using System.Text.Json;

namespace Kelpie;

// A trusted host can serialize this snapshot. Provider keys, grants, approval
// responses and pending requests are intentionally outside the snapshot.
public sealed record SessionState(Message[] Messages, TodoItem[] Todos,
    Dictionary<string, JsonElement> Store, Dictionary<string, string> Outputs,
    User[] Steering, User[] FollowUps, QueueMode SteeringMode, QueueMode FollowUpMode);
