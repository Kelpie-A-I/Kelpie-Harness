using System.Collections.Frozen;
using System.Text.Json;

namespace Kelpie;

public sealed class Workspace(IReadOnlyDictionary<string, ReadGrant> grants,
    ApprovalMode mode = ApprovalMode.Ask, Confirm? ask = null, Confirm? recommend = null,
    Func<string, CancellationToken, Task<string>>? clarify = null, Sandbox? sandbox = null,
    IReadOnlyList<ScriptModel>? models = null)
{
    internal readonly CodeMode Scripts = new();
    internal Action<ScriptAttemptReport>? ObserveScripts { get; init; }
    public Sandbox Isolation { get; } = sandbox ?? new();
    private volatile TaskDiffJournal? taskChanges;
    private TaskDiffJournal? TaskChanges { get => taskChanges; set => taskChanges = value; }
    private bool DelegateWorkspace { get; init; }
    private bool IsolatedWorktree { get; init; }
    internal void BeginDiffTask() => TaskChanges = new();
    internal async Task<TaskDiffJournal?> BeginDiffRunAsync(bool newTask, bool readOnly, CancellationToken token)
    {
        if (newTask && !DelegateWorkspace) BeginDiffTask();
        var journal = TaskChanges;
        if (readOnly || Isolation.Root == null || journal == null || DelegateWorkspace && !IsolatedWorktree)
            return null;
        await journal.StartAsync(Isolation, token);
        return journal;
    }
    public WorkspaceDiff TaskDiff() => TaskChanges?.Read() ?? new("task", null, false, false, []);
    public Task<WorkspaceDiff> GitDiffAsync(CancellationToken token = default) => GitWorkspaceDiff.ReadAsync(Isolation, token);

    public TodoBoard Todos { get; } = new();
    private readonly ScriptModel[] scriptModels = models?.ToArray() ?? [];
    public Func<ScriptDecisionRequest, CancellationToken, ValueTask<bool>>? AuthorizeScriptDecision { get; init; }
    // Optional trusted availability check. An unknown/selective authorization still
    // requires the per-payload check in the broker.
    public Func<string, bool>? CanAuthorizeScriptDecisions { get; init; }

    internal DecisionEngine? ScriptDecisionEngine(bool readOnly, IDecisionEngine? decisions) =>
        !readOnly && Isolation.Scope != SandboxScope.ReadOnly &&
        decisions is DecisionEngine { ScriptEnabled: true } engine &&
        CanAuthorizeScriptDecisions?.Invoke(engine.ProviderId) != false ? engine : null;
    // Hosts with mutable external resources can supply a permission/resource epoch. Null disables reuse.
    public Func<string?>? DecisionCacheVersion { get; init; }
    private sealed class ResourceEpoch { public long Sequence; }
    private ResourceEpoch Epoch { get; init; } = new();
    internal Guid ResourceScope { get; init; } = Guid.NewGuid();
    internal void AdvanceDecisionEpoch() => Interlocked.Increment(ref Epoch.Sequence);
    internal DecisionShareScope? ShareScope()
    {
        var version = DecisionCacheVersion == null ? "" : DecisionCacheVersion();
        return version is { Length: <= 1024 } ? new(ResourceScope, Volatile.Read(ref Epoch.Sequence), version) : null;
    }
    internal Workspace ForSubagent(Sandbox? tree = null, Guid? worktreeId = null)
    {
        bool separate = tree != null && tree.Root != Isolation.Root;
        return new(resources.Where(x => !x.Value.MainSessionOnly && (tree == null || !x.Value.Mutates)).ToDictionary(),
            mode, ask, recommend, clarify, tree ?? Isolation, scriptModels)
        {
            AuthorizeScriptDecision = AuthorizeScriptDecision, CanAuthorizeScriptDecisions = CanAuthorizeScriptDecisions,
            DecisionCacheVersion = DecisionCacheVersion,
            ResourceScope = separate ? Guid.NewGuid() : ResourceScope,
            Epoch = separate ? new() : Epoch,
            DelegateWorkspace = true,
            IsolatedWorktree = separate,
            TaskChanges = separate ? worktreeId is Guid id ? TaskChanges?.ForWorktree(id) : null : TaskChanges
        };
    }
    public void Reset() { Scripts.Clear(); Todos.Clear(); if (!DelegateWorkspace) TaskChanges = null; }

    public Dictionary<string, string> Tools(bool readOnly)
    {
        readOnly |= Isolation.Scope == SandboxScope.ReadOnly;
        Dictionary<string, string> tools = new()
        {
            ["read"] = "Read the text of an authorized resource using its exact key.",
            ["todo"] = "Manage session tasks using {action:'list'|'add'|'update',id?,text?,status?}.",
            ["tool_search"] = "Search available operations using {query}."
        };
        if (clarify != null) tools["ask_user"] = "Ask a clarification using {question}.";
        if (Isolation.Root != null)
        {
            tools["read"] = "Read {resource} by key or {path,offset?,limit?} in the workspace.";
            tools["ls"] = "List directory entries using {path}.";
            tools["grep"] = "Search workspace text using {path,pattern}.";
            tools["verify_text"] = "Check exact UTF-8 file contents with {path,expected}. Read-only and repeatable after edits; returns matches and exit_code (0 match, 1 mismatch).";
            tools["find"] = "Find files using {path,pattern} and a glob.";
            tools["semantic_find"] = "Find relevant authorized files by meaning using {query,path?,pattern?,limit?}. It may return no adequate result.";
            if (!readOnly)
            {
                tools["write"] = "Write a file using {path,content}.";
                tools["edit"] = "Replace a unique literal using {path,oldText,newText}.";
                const string isolated = "Run {command,timeout?} in a disposable workspace copy. Use write or edit to persist changes.";
                if (OperatingSystem.IsWindows() && WindowsShell.PS.Value is { } ps)
                    tools["powershell"] = ps.Name + (ps.Legacy ? " (limited Windows PowerShell, use .NET System.IO and Console methods, no module autoloading). " : ". ") + isolated;
                if (!OperatingSystem.IsWindows() || WslRunner.Enabled || Isolation.Scope == SandboxScope.FullAccess)
                    tools["bash"] = "Run {command,timeout?} in the configured Bash environment.";
                else if (WindowsShell.Bash.Value != null) tools["bash"] = isolated;
                if (tools.TryGetValue(Isolation.DefaultShell, out var description))
                    tools["shell"] = Isolation.DefaultShell + ". " + description;
                else if (Isolation.DefaultShell == "cmd" && WindowsShell.CommandPrompt.Value != null)
                    tools["shell"] = "cmd.exe. " + isolated;
            }
        }
        foreach (var key in Catalog(readOnly))
        {
            var name = Alias(key);
            if (name == null) continue;
            var grant = resources[key];
            tools[name] = !string.IsNullOrWhiteSpace(grant.Metadata?.Description)
                ? grant.Metadata.Description!
                : "Call the bound operation " + key + (grant.ExecuteWithArguments == null ? " with {}." : ".");
        }
        return tools;
    }

    private static readonly JsonElement EmptyObjectSchema =
        JsonDocument.Parse("""{"type":"object","properties":{},"additionalProperties":false}""").RootElement.Clone();
    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();

    private static string? Alias(string key) => key switch
    {
        "control/observe" => "control_observe",
        "control/act" => "control_act",
        "vault/request" => "request_credential",
        _ when key.StartsWith("mcp/", StringComparison.Ordinal) => "mcp__" + CatalogFormatter.SanitizeIdentifier(key[4..]),
        _ => null
    };

    private static bool BoundTool(string name) =>
        name is "control_observe" or "control_act" or "request_credential" || name.StartsWith("mcp__", StringComparison.Ordinal);

    internal static string? NamespaceOf(string key, ReadGrant grant)
    {
        if (!key.StartsWith("mcp/", StringComparison.Ordinal)) return null;
        if (!string.IsNullOrWhiteSpace(grant.Metadata?.Namespace))
        {
            var ns = grant.Metadata.Namespace.Trim();
            if (ns.StartsWith("mcp__", StringComparison.Ordinal)) ns = ns[5..];
            return "mcp__" + CatalogFormatter.SanitizeIdentifier(ns);
        }
        var rest = key[4..];
        int slash = rest.IndexOf('/');
        return slash > 0 ? "mcp__" + CatalogFormatter.SanitizeIdentifier(rest[..slash]) : "mcp";
    }

    internal Dictionary<string, ScriptToolInfo> ScriptCatalog(bool readOnly,
        IReadOnlyDictionary<string, string>? extraTools = null)
    {
        readOnly |= Isolation.Scope == SandboxScope.ReadOnly;
        var result = new Dictionary<string, ScriptToolInfo>(StringComparer.Ordinal);
        foreach (var pair in Tools(readOnly))
            if (!pair.Key.StartsWith("mcp__", StringComparison.Ordinal))
                result[pair.Key] = new(pair.Key, pair.Value);
        foreach (var pair in extraTools ?? new Dictionary<string, string>())
            result.TryAdd(pair.Key, new(pair.Key, pair.Value));
        foreach (var key in Catalog(readOnly))
        {
            var name = Alias(key);
            if (name == null) continue;
            var grant = resources[key];
            var description = !string.IsNullOrWhiteSpace(grant.Metadata?.Description)
                ? grant.Metadata.Description!
                : "Call the bound operation " + key + (grant.ExecuteWithArguments == null ? " with {}." : ".");
            result[name] = new(name, description, NamespaceOf(key, grant), grant.Metadata?.NamespaceDescription,
                grant.Metadata?.InputSchema ?? (grant.ExecuteWithArguments == null ? EmptyObjectSchema : null),
                grant.Metadata?.OutputSchema);
        }
        foreach (var pair in result.ToArray())
            result[pair.Key] = pair.Value with { Contract = ScriptToolContracts.Describe(pair.Value, Isolation.Root != null) };
        return result;
    }

    internal string FormatMcpNamespaces(bool readOnly,
        int charBudget = CatalogFormatter.DefaultNamespaceCharBudget)
    {
        var mcpTools = ScriptCatalog(readOnly).Values
            .Where(t => t.Name.StartsWith("mcp__", StringComparison.Ordinal))
            .ToArray();
        return CatalogFormatter.FormatMcpNamespaces(mcpTools, charBudget);
    }

    private static string FormatSchemaError(string toolName, ToolMetadata? metadata, string reason)
    {
        var msg = $"Invalid arguments for {toolName}: {reason}";
        if (metadata?.InputSchema is JsonElement schema)
            msg += " Expected inputSchema: " + CatalogFormatter.CollapseAndTruncate(schema.GetRawText(), 1000);
        return msg;
    }

    private static string? ValidateMcpArguments(JsonElement args, JsonElement? inputSchema)
    {
        if (args.ValueKind != JsonValueKind.Object)
            return "Expected a JSON object of arguments.";
        if (inputSchema is not JsonElement schema || schema.ValueKind != JsonValueKind.Object)
            return null;
        if (schema.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in required.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String &&
                    !args.TryGetProperty(item.GetString()!, out _))
                    return $"Missing required argument '{item.GetString()}'.";
            }
        }
        bool hasProperties = schema.TryGetProperty("properties", out var properties) &&
            properties.ValueKind == JsonValueKind.Object;
        bool disallowExtra = schema.TryGetProperty("additionalProperties", out var additional) &&
            additional.ValueKind == JsonValueKind.False;
        foreach (var property in args.EnumerateObject())
        {
            if (hasProperties && properties.TryGetProperty(property.Name, out var propSchema) &&
                propSchema.ValueKind == JsonValueKind.Object)
            {
                if (propSchema.TryGetProperty("type", out var typeElement) &&
                    !MatchesJsonType(property.Value, typeElement))
                    return $"Argument '{property.Name}' must have type {typeElement.GetRawText()}.";
            }
            else if (disallowExtra)
                return $"Unexpected argument '{property.Name}'.";
        }
        return null;
    }

    private static bool MatchesJsonType(JsonElement value, JsonElement typeSpec)
    {
        static bool MatchesSingle(JsonElement val, string? type) => type switch
        {
            "string" => val.ValueKind == JsonValueKind.String,
            "integer" => val.ValueKind == JsonValueKind.Number && val.TryGetInt64(out _),
            "number" => val.ValueKind == JsonValueKind.Number,
            "boolean" => val.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "array" => val.ValueKind == JsonValueKind.Array,
            "object" => val.ValueKind == JsonValueKind.Object,
            "null" => val.ValueKind == JsonValueKind.Null,
            _ => true
        };
        if (typeSpec.ValueKind == JsonValueKind.String)
            return MatchesSingle(value, typeSpec.GetString());
        if (typeSpec.ValueKind == JsonValueKind.Array)
            return typeSpec.EnumerateArray().Any(t => t.ValueKind == JsonValueKind.String && MatchesSingle(value, t.GetString()));
        return true;
    }

    private readonly FrozenDictionary<string, ReadGrant> resources =
        grants.ToFrozenDictionary(StringComparer.Ordinal);

    internal bool MayMutate(ReadCall call) =>
        Sandbox.Changes(call.Name) ||
        call.Name == "read" && resources.TryGetValue(call.Resource, out var grant) && grant.Mutates ||
        BoundTool(call.Name) &&
        resources.Any(x => Alias(x.Key) == call.Name && x.Value.Mutates);

    internal bool CanRunInParallel(ReadCall call) =>
        call.Name is "ls" or "grep" or "find" or "tool_search" ||
        call.Name == "read" && (!resources.TryGetValue(call.Resource, out var grant) ||
            !grant.Mutates && !grant.RequiresApproval && !grant.MandatoryConfirmation);

    public IEnumerable<string> Catalog(bool readOnly) =>
        resources.Where(x => (!readOnly && Isolation.Scope != SandboxScope.ReadOnly) || !x.Value.Mutates).Select(x => x.Key);

    public Task<Result> ExecuteAsync(ReadCall call, CancellationToken token,
        bool readOnly = false, IDecisionModel? advisor = null, Action<Activity>? report = null,
        Func<ReadCall, CancellationToken, Task<Result>>? nestedDispatch = null,
        IReadOnlyDictionary<string, string>? extraTools = null,
        Func<Activity, Task>? progress = null, IDecisionEngine? decisions = null) =>
        ExecuteCoreAsync(call, token, readOnly, advisor, report, nestedDispatch, extraTools, progress, decisions, null, 0);

    internal async Task<Result> ExecuteCoreAsync(ReadCall call, CancellationToken token,
        bool readOnly, IDecisionModel? advisor, Action<Activity>? report,
        Func<ReadCall, CancellationToken, Task<Result>>? nestedDispatch,
        IReadOnlyDictionary<string, string>? extraTools,
        Func<Activity, Task>? progress, IDecisionEngine? decisions, GoalReplayJournal? goalReplay, int goalAttempt,
        SemanticJudge? semanticJudge = null)
    {
        readOnly |= Isolation.Scope == SandboxScope.ReadOnly;
        token.ThrowIfCancellationRequested();
        var requestedCall = call;
        Result Denied() => new(call.Id, false, "Invalid or unauthorized request.");
        if (call.RejectedCodeArgumentBytes != null || string.IsNullOrWhiteSpace(call.Id) || string.IsNullOrWhiteSpace(call.Resource)
            || call.Resource.Length > 262144) return Denied();

        if (call.Name == "semantic_find")
            return await SemanticFileSearch.RunAsync(call, Isolation, semanticJudge,
                nestedDispatch ?? ((nested, ct) => ExecuteAsync(nested, ct, readOnly: true, advisor, report)), token);
        if (call.Name == "codemode")
        {
            var result = await Scripts.Run(call, ScriptCatalog(readOnly, extraTools), readOnly ? [] : scriptModels,
                nestedDispatch ?? ((nested, ct) => ExecuteAsync(nested, ct, readOnly, advisor, report)), token,
                ScriptDecisionEngine(readOnly, decisions),
                AuthorizeScriptDecision, DecisionCacheVersion, ObserveScripts, progress);
            return result with { OutputOrigin = "script" };
        }
        try
        {
            if (call.Name == "todo") return Todos.Apply(call, report);
            if (call.Name == "tool_search")
            {
                var query = Field(call.Resource, "query");
                var matches = ScriptCatalog(readOnly).Values
                    .OrderBy(x => x.Name, StringComparer.Ordinal)
                    .Where(x => (x.Name + " " + x.Description + " " + x.Namespace + " " + x.NamespaceDescription)
                        .Contains(query, StringComparison.OrdinalIgnoreCase))
                    .Select(x => new { name = x.Name, description = x.Description, @namespace = x.Namespace })
                    .Concat(Catalog(readOnly)
                        .Where(key => !key.StartsWith("mcp/", StringComparison.Ordinal) &&
                            ("read " + key).Contains(query, StringComparison.OrdinalIgnoreCase))
                        .Select(key => new { name = "read", description = key, @namespace = (string?)null }));
                return new(call.Id, true, JsonSerializer.Serialize(matches.Take(50)));
            }
            if (call.Name is "ask" or "ask_user" && clarify != null)
                return new(call.Id, true, await clarify(Field(call.Resource, "question"), token));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        { return Denied(); }
        ReadGrant? resolvedGrant = null;
        string? mcpKey = null;
        JsonElement? mcpArgs = null;
        if (BoundTool(call.Name))
        {
            var keys = Catalog(readOnly).Where(k => Alias(k) == call.Name).Take(2).ToArray();
            if (keys.Length != 1) return Denied();
            mcpKey = keys[0];
            var boundGrant = resources[mcpKey];
            if (boundGrant.ExecuteWithArguments == null)
            {
                if (call.Resource != "{}")
                    return new(call.Id, false, $"Invalid arguments for {call.Name}. Expected {{}} (fixed bound arguments).");
                call = call with { Name = "read", Resource = keys[0] };
            }
            else
            {
                JsonElement parsed;
                try
                {
                    using var doc = JsonDocument.Parse(call.Resource);
                    parsed = doc.RootElement.Clone();
                }
                catch (JsonException)
                {
                    return new(call.Id, false, FormatSchemaError(call.Name, boundGrant.Metadata, "Expected a JSON object of arguments."));
                }
                if (ValidateMcpArguments(parsed, boundGrant.Metadata?.InputSchema) is string reason)
                    return new(call.Id, false, FormatSchemaError(call.Name, boundGrant.Metadata, reason));
                resolvedGrant = boundGrant;
                mcpArgs = parsed;
            }
        }
        if (call.Name == "read" && Scripts.Output(call.Resource) is string stored)
            return new(call.Id, true, stored) { OutputOrigin = "script" };
        if (call.Name == "code")
        {
            Script? script;
            try { script = JsonSerializer.Deserialize<Script>(call.Resource); }
            catch (JsonException) { return Denied(); }
            if (script?.Steps is not { Length: >= 1 and <= 8 } steps ||
                script.Return is not { Length: >= 1 and <= 8 } indices ||
                indices.Any(i => i < 0 || i >= steps.Length) ||
                steps.Any(key => string.IsNullOrWhiteSpace(key) || !Catalog(readOnly).Contains(key)))
                return Denied();

            var results = new List<string>();
            foreach (var key in steps)
            {
                var step = new ReadCall($"{call.Id}.{results.Count}", "read", key);
                var result = nestedDispatch != null ? await nestedDispatch(step, token)
                    : await ExecuteAsync(step, token, readOnly, advisor, report);
                if (!result.Success) return result with { Id = call.Id };
                results.Add(result.Text);
            }
            return new(call.Id, true, JsonSerializer.Serialize(indices.Select(i => results[i]))) { OutputOrigin = "script" };
        }

        var grant = resolvedGrant;
        bool workspaceSource = false;
        if (grant == null)
        {
            if (call.Name == "read" && resources.TryGetValue(call.Resource, out var bound)) grant = bound;
            else
            {
                grant = Isolation.Bind(call, readOnly, TaskChanges);
                workspaceSource = grant != null;
            }
        }
        if (grant == null || readOnly && grant.Mutates) return Denied();
        if (mcpArgs == null && grant.ExecuteWithArguments != null)
        {
            if (ValidateMcpArguments(EmptyObject, grant.Metadata?.InputSchema) is string reason)
                return new(call.Id, false, FormatSchemaError(call.Resource, grant.Metadata, reason));
            mcpArgs = EmptyObject;
        }

        var replay = grant.Mutates && goalAttempt > 0 ? goalReplay : null;
        async Task<Result> VerifyEarlier(GoalReplayJournal.Receipt receipt)
        {
            bool? stillPresent = await receipt.VerifyAsync(token);
            var (kind, detail) = stillPresent switch
            {
                true => ("goal_operation_skipped", "Earlier Goal effect verified in current state; no operation was repeated."),
                false => ("goal_operation_conflict", "Earlier Goal effect is no longer present. Inspect current state and obtain current authorization before re-planning. No operation was repeated."),
                null => ("goal_operation_unknown", "Earlier Goal operation has an unknown current outcome. Verify independently before re-planning. No operation was repeated.")
            };
            if (stillPresent == null && Isolation.Root != null && call.Name is "bash" or "shell" or "powershell")
                detail += " For exact file-content verification, use the read-only verify_text tool instead.";
            var activity = new Activity(kind, detail, Call: requestedCall);
            if (progress != null) await progress(activity);
            else report?.Invoke(activity);
            return new(call.Id, stillPresent == true, detail);
        }
        var earlier = replay?.Find(ResourceScope, call);
        if (earlier != null)
        {
            if (grant.ShellCommand is not string command ||
                !earlier.CanRecheck(goalAttempt, replay!.Revision(ResourceScope)))
                return await VerifyEarlier(earlier);

            // A file change makes verification useful, but cannot authorize a shell.
            // Never use an automatic approval recommendation for a repeat.
            if (Isolation.RepeatableGoalChecks?.Contains((call.Name, command)) != true)
            {
                if (ask == null) return await VerifyEarlier(earlier);
                if (!await ask(call, token)) return new(call.Id, false, "Repeat approval denied.");
            }
        }
        else if (grant.MandatoryConfirmation || grant.RequiresApproval && mode != ApprovalMode.FullAccess)
        {
            bool approved = false;
            if (!grant.MandatoryConfirmation && mode == ApprovalMode.ApproveForMe &&
                grant.EligibleForAutomaticApproval)
            {
                approved = recommend != null
                    ? await recommend(call, token)
                    : await advisor.Suggest(Decision.Approval, call.Resource, ["ask", "approve"], token) == "approve";
            }
            token.ThrowIfCancellationRequested();
            if (approved)
            {
                var activity = new Activity("approval_automatic", Call: requestedCall);
                if (progress != null) await progress(activity);
                else report?.Invoke(activity);
            }
            if (!approved && (ask == null || !await ask(call, token)))
                return new(call.Id, false, "Approval denied.");
        }

        token.ThrowIfCancellationRequested();
        Task UpdateAsync(string detail)
        {
            token.ThrowIfCancellationRequested();
            var activity = new Activity("tool_execution_update", detail, Call: requestedCall);
            if (progress != null) return progress(activity);
            report?.Invoke(activity);
            return Task.CompletedTask;
        }

        GoalReplayJournal.Receipt? started = null;
        if (replay != null)
        {
            started = replay.Start(ResourceScope, call, out bool mayExecute, goalAttempt, earlier);
            if (!mayExecute) return await VerifyEarlier(started);
        }
        report?.Invoke(new("execute", call.Resource));
        var trace = grant.McpTool is { } mcp
            ? new ExecutionTrace(Guid.NewGuid(), ExecutionTrace.Current, System.Diagnostics.Stopwatch.GetTimestamp(),
                Mcp: mcp with { Connector = mcp.Connector ?? (mcpKey != null ? mcpKey[4..] :
                    call.Resource.StartsWith("mcp/", StringComparison.Ordinal) ? call.Resource[4..] : null) })
            : null;
        async Task ReportMcp(string kind, ExecutionTrace stamp)
        {
            var activity = new Activity(kind) { Trace = stamp };
            if (progress != null) await progress(activity);
            else report?.Invoke(activity);
        }
        string mcpStatus = "failed";
        if (trace != null) await ReportMcp("mcp_tool_start", trace);
        try
        {
            var text = mcpArgs is JsonElement args && grant.ExecuteWithArguments != null
                ? await grant.ExecuteWithArguments(args, token)
                : grant.ReadWithProgress == null
                    ? await grant.Read(token)
                    : await grant.ReadWithProgress(UpdateAsync, token);
            if (started != null)
            {
                if (call.Name is "write" or "edit") replay!.Changed(ResourceScope);
                started.Succeed(grant.VerifyGoalEffect, replay!.Revision(ResourceScope));
            }
            mcpStatus = "completed";
            return new(call.Id, true, text)
            {
                OutputOrigin = workspaceSource ? "workspace" : grant.OutputOrigin,
                ScreenOutput = grant.ScreenOutput,
                DecisionScreeningProvider = grant.DecisionScreeningProvider
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or HttpRequestException or JsonException or System.ComponentModel.Win32Exception)
        {
            return new(call.Id, false, "Resource unavailable.");
        }
        catch (OperationCanceledException) { mcpStatus = "cancelled"; throw; }
        finally
        {
            if (trace != null) await ReportMcp("mcp_tool_end",
                trace with { Ended = System.Diagnostics.Stopwatch.GetTimestamp(), Status = mcpStatus });
        }
    }

    private static string Field(string resource, string key)
    {
        if (!resource.StartsWith('{')) return resource;
        using var json = JsonDocument.Parse(resource);
        return json.RootElement.GetProperty(key).GetString() ?? throw new JsonException();
    }

    private sealed record Script(string[] Steps, int[] Return);
}
