using Kelpie.Runtime.Autonomous;
using Kelpie;
using Kelpie.Providers;
using Kelpie.Runtime;

public sealed class Configuration(HttpClient client, SubagentProfileStore subagentProfiles, ControlRegistry control, VaultHost vault)
{
    internal Dictionary<string, TokenPrice> Prices { get; } =
        System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, TokenPrice>>(
            Environment.GetEnvironmentVariable("KELPIE_TOKEN_PRICES") ?? "{}") ?? [];

    private readonly HashSet<(string, string)> repeatableChecks = LoadChecks();

    private static HashSet<(string, string)> LoadChecks()
    {
        var json = Environment.GetEnvironmentVariable("KELPIE_REPEATABLE_GOAL_CHECKS") ?? "{}";
        var entries = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string[]>>(json)
            ?? throw new ArgumentException("Invalid Goal check configuration.");
        HashSet<(string, string)> checks = [];
        foreach (var (tool, commands) in entries)
        {
            if (tool is not ("bash" or "powershell" or "shell") || commands == null)
                throw new ArgumentException("Expected a shell tool and an array of commands.");
            foreach (var command in commands)
            {
                if (string.IsNullOrWhiteSpace(command)) throw new ArgumentException("Empty Goal check.");
                checks.Add((tool, command));
            }
        }
        return checks;
    }

    private CacheRates? Rates(string alias) => Prices.TryGetValue(alias, out var price)
        ? new(price.Input, price.Cached, price.CacheWrite) : null;

    public string? RemoteName { get; } = Environment.GetEnvironmentVariable("KELPIE_MODEL");
    private readonly string? key = Environment.GetEnvironmentVariable("KELPIE_API_KEY");
    private readonly string? url = Environment.GetEnvironmentVariable("KELPIE_CHAT_URL");
    private readonly string? snapKey = SubQ.ApiKey;
    private readonly string? jevKey = Environment.GetEnvironmentVariable("TYPESAFE_API_KEY");
    private readonly string? commandKey = Environment.GetEnvironmentVariable("CMD_API_KEY");
    private readonly string? goKey = Environment.GetEnvironmentVariable("OPENCODE_API_KEY");
    public bool CanUseJev => !string.IsNullOrWhiteSpace(jevKey) && Jev.ConfiguredModel != null;
    public bool CanUseSnap => !string.IsNullOrWhiteSpace(snapKey) && SubQ.DecisionModel != null;
    public bool CanUseExternal => !string.IsNullOrWhiteSpace(RemoteName) && !string.IsNullOrWhiteSpace(key)
        && Uri.TryCreate(url, UriKind.Absolute, out var endpoint) && endpoint.Scheme == "https";

    public Dictionary<string, ModelProfile> Models(bool includeVault = true)
    {
        Dictionary<string, ModelProfile> profiles = [];
        if (CanUseExternal)
            profiles.Add("external", new(new Chat(client, new Uri(url!), RemoteName!, key))
                { Identity = new("custom", RemoteName) });
        if (SubQ.ApiKey is string subqKey && SubQ.ChatModel != null)
            profiles.Add("savant", SubQ.Profile(client, subqKey,
                Environment.GetEnvironmentVariable("KELPIE_AUTO_SAVANT") == "1"));
        foreach (var (alias, profile) in profiles.ToArray())
            profiles[alias] = profile with { Cache = profile.Cache with { Rates = Rates(alias) } };
        if (Environment.GetEnvironmentVariable("KELPIE_PROFILES") is string file)
            RemoteProfile.Register(profiles, client, file, Environment.GetEnvironmentVariable, Rates, vault.Client, includeVault);
        return profiles;
    }

    public Dictionary<string, DecisionProfile.Registered> DecisionModels(bool includeVault = true)
    {
        Dictionary<string, DecisionProfile.Registered> decisions = new(StringComparer.Ordinal);
        if (CanUseSnap)
            decisions["snap"] = new("subq", SubQ.SnapModel, (input, output) =>
                new Snap(client, snapKey!) { InputPricePerMillion = input, OutputPricePerMillion = output });
        if (CanUseJev)
            decisions["jev"] = new("typesafe", Jev.ConfiguredModel!, (input, output) =>
                new Jev(client, jevKey!) { InputPricePerMillion = input, OutputPricePerMillion = output });
        if (!string.IsNullOrWhiteSpace(commandKey) && CommandCodeDecision.ConfiguredModel != null)
            decisions["command-code-jev"] = new("command-code", CommandCodeDecision.ConfiguredModel, (input, output) =>
                new CommandCodeDecision(client, commandKey!) { InputPricePerMillion = input, OutputPricePerMillion = output });
        if (!string.IsNullOrWhiteSpace(goKey) && OpenCodeDecision.ConfiguredModel != null)
            decisions["opencode-go-jev"] = new("opencode-go", OpenCodeDecision.ConfiguredModel, (input, output) =>
                new OpenCodeDecision(client, goKey!) { InputPricePerMillion = input, OutputPricePerMillion = output });
        if (Environment.GetEnvironmentVariable("KELPIE_DECISION_PROFILES") is string file)
            DecisionProfile.Register(decisions, client, file, Environment.GetEnvironmentVariable, vault.Client, includeVault);
        return decisions;
    }

    public async Task<ProviderDiscovery[]> DiscoverModelsAsync(CancellationToken token)
    {
        var targets = new Dictionary<string, (Uri Endpoint, string? Key)>(StringComparer.Ordinal);
        if (SubQ.ApiKey is string subqKey)
            targets["subq"] = (SubQ.ModelsEndpoint, subqKey);
        if (CanUseExternal && ProviderCatalog.ModelsEndpoint("custom", url) is Uri extEndpoint)
            targets["external"] = (extEndpoint, key);
        if (Environment.GetEnvironmentVariable("KELPIE_PROFILES") is string file)
        {
            var definitions = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, RemoteProfile>>(File.ReadAllText(file),
                new System.Text.Json.JsonSerializerOptions { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow }) ?? [];
            foreach (var definition in definitions.Values)
            {
                if (definition.CredentialReference != null || targets.ContainsKey(definition.Provider)) continue;
                var credential = definition.KeyVariable == null ? null : Environment.GetEnvironmentVariable(definition.KeyVariable);
                if (definition.KeyVariable != null && string.IsNullOrWhiteSpace(credential)) continue;
                try
                {
                    if (ProviderCatalog.ModelsEndpoint(definition.Provider, definition.Endpoint) is Uri endpoint)
                        targets[definition.Provider] = (endpoint, credential);
                }
                catch (InvalidDataException) { }
            }
        }
        return await Task.WhenAll(targets.OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => ModelDiscovery.FetchAsync(client, x.Key, x.Value.Endpoint, x.Value.Key, token)));
    }

    public bool Allows(SandboxScope scope) => Enum.IsDefined(scope) &&
        (scope != SandboxScope.FullAccess || Environment.GetEnvironmentVariable("KELPIE_ALLOW_HOST") == "1");

    public bool Supports(bool snap, string? decisionModel)
    {
        if (snap && decisionModel is not (null or "snap")) return false;
        string? target = decisionModel ?? (snap ? "snap" : null);
        return target == null || DecisionModels().ContainsKey(target);
    }

    public Conversation Open(string project, ApprovalMode mode, bool snap, SandboxScope scope = SandboxScope.Workspace,
        string? decisionModel = null, Guid? controlSession = null, bool waitForCredentials = false)
    {
        if (!Supports(snap, decisionModel)) throw new ArgumentException("Decision model unavailable or conflicting.");
        string? target = decisionModel ?? (snap ? "snap" : null);
        var tariff = target == null ? null : Prices.GetValueOrDefault(target);
        var decision = target == null ? null : DecisionModels()[target];
        IDecisionModel? advisor = decision?.Create(tariff?.Input, tariff?.Output);
        if (!Allows(scope)) throw new ArgumentException("Sandbox scope not enabled by host.");
        string? retrievalProvider = Environment.GetEnvironmentVariable("KELPIE_RETRIEVAL_DECISION_PROVIDER");
        if (retrievalProvider != null && (string.IsNullOrWhiteSpace(retrievalProvider) ||
            retrievalProvider.Length > 128 || retrievalProvider.Any(char.IsControl)))
            throw new ArgumentException("Invalid semantic retrieval decision provider.");
        var sandbox = new Sandbox(scope, Environment.GetEnvironmentVariable("KELPIE_WORKSPACE"),
            allowHostAccess: scope == SandboxScope.FullAccess)
            { RepeatableGoalChecks = repeatableChecks, RetrievalDecisionProvider = retrievalProvider };
        if (sandbox.Root != null && scope != SandboxScope.ReadOnly &&
            Environment.GetEnvironmentVariable("KELPIE_WORKTREES") is string directory)
            sandbox = new Sandbox(scope, sandbox.Root, allowHostAccess: scope == SandboxScope.FullAccess)
                { RepeatableGoalChecks = repeatableChecks, RetrievalDecisionProvider = retrievalProvider,
                    Trees = new WorkerTrees(sandbox.Root, directory) };
        var grants = new Dictionary<string, ReadGrant>
        {
            ["note"] = new(_ => Task.FromResult("The lighthouse opens at sunrise."), EligibleForAutomaticApproval: true)
        };
        // Freeze only files explicitly selected by the host. Model input is never used as a path.
        if (Environment.GetEnvironmentVariable("KELPIE_FILES") is string files)
        {
            foreach (string path in files.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                using var input = File.OpenRead(path);
                if (input.Length > 65536) throw new IOException("Workspace file exceeds 64 KiB.");
                using var reader = new StreamReader(input);
                var snapshot = reader.ReadToEnd();
                grants.Add("file/" + Path.GetFileName(path), new(_ => Task.FromResult(snapshot)));
            }
        }
        var archive = Environment.GetEnvironmentVariable("KELPIE_ARCHIVE") is string pathRoot
            ? new ToolArchive(pathRoot, sandbox.Root) : null;
        var targets = vault.RequestTargets();
        var skills = Bindings.Load(grants, client, vault, targets);
        if (vault.Store is { } store && targets.Count > 0)
            grants.Add("vault/request", store.BindRequestTool(targets));
        if (controlSession.HasValue)
        {
            var lease = control.Find(controlSession.Value);
            if (lease == null || lease.Owner != project || lease.Status.Phase != ControlPhase.Active)
                throw new ControlUnavailableException("No active control attachment is authorized for this conversation.");
            ControlGrants.Add(grants, lease);
        }
        var profiles = Models();
        var fallback = profiles.FirstOrDefault(p => p.Value.Automatic).Key ?? "savant";
        var authorization = ScriptDecisionAuthorization.DenyAll;
        if (Environment.GetEnvironmentVariable("KELPIE_SCRIPT_DECISION_AUTHORIZATION") is string authorizationJson)
        {
            authorization = System.Text.Json.JsonSerializer.Deserialize<ScriptDecisionAuthorization>(authorizationJson,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
                { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow })
                ?? throw new ArgumentException("Expected script decision authorization.");
            authorization.Validate();
        }
        var conversation = new Conversation(project, new ModelCatalog(fallback, profiles), grants, mode,
            advisor, skills, sandbox, archive: archive, subagentProfiles: subagentProfiles.Snapshot,
            decisionIdentity: decision == null ? null : new(decision.Provider, decision.Model, target),
            telemetryPrices: Prices) { ScriptDecisionAuthorization = authorization, WaitForCredentials = waitForCredentials };
        conversation.Agent.DefaultDecisionPolicy = ConfiguredDecisionPolicy;
        return conversation;
    }

    internal DecisionPolicy ConfiguredDecisionPolicy => ReadDecisionPolicy();

    private static DecisionPolicy ReadDecisionPolicy()
    {
        if (Environment.GetEnvironmentVariable("KELPIE_DECISION_POLICY") is not string json) return new();
        var policy = System.Text.Json.JsonSerializer.Deserialize<DecisionPolicy>(json,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
            { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow })
            ?? throw new ArgumentException("Expected decision policy.");
        policy.Validate();
        return policy;
    }
}
