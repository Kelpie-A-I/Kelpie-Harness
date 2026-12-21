using Kelpie;
using Kelpie.Providers;
using Kelpie.Runtime;

public sealed class Configuration(HttpClient client, LocalCatalog catalog)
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
    private readonly string? snapKey = SubQ.SnapKey;
    private readonly string? jevKey = Environment.GetEnvironmentVariable("TYPESAFE_API_KEY");
    private readonly string? commandKey = Environment.GetEnvironmentVariable("CMD_API_KEY");
    private readonly string? goKey = Environment.GetEnvironmentVariable("OPENCODE_API_KEY");
    public bool CanUseJev => !string.IsNullOrWhiteSpace(jevKey);
    public bool CanUseSnap => !string.IsNullOrWhiteSpace(snapKey);
    public bool CanUseExternal => !string.IsNullOrWhiteSpace(RemoteName) && !string.IsNullOrWhiteSpace(key)
        && Uri.TryCreate(url, UriKind.Absolute, out var endpoint) && endpoint.Scheme == "https";

    public Dictionary<string, ModelProfile> Models()
    {
        Dictionary<string, ModelProfile> profiles = [];
        if (catalog.Installed != null) profiles.Add("local", catalog.Installed);
        if (CanUseExternal)
            profiles.Add("external", new(new Chat(client, new Uri(url!), RemoteName!, key)));
        if (SubQ.SavantKey is string savantKey)
            profiles.Add("savant", SubQ.Profile(client, savantKey,
                Environment.GetEnvironmentVariable("KELPIE_AUTO_SAVANT") == "1"));
        foreach (var (alias, profile) in profiles.ToArray())
            profiles[alias] = profile with { Cache = profile.Cache with { Rates = Rates(alias) } };
        if (Environment.GetEnvironmentVariable("KELPIE_PROFILES") is string file)
            RemoteProfile.Register(profiles, client, file, Environment.GetEnvironmentVariable, Rates);
        return profiles;
    }

    public bool Allows(SandboxScope scope) => Enum.IsDefined(scope) &&
        (scope != SandboxScope.FullAccess || Environment.GetEnvironmentVariable("KELPIE_ALLOW_HOST") == "1");

    public bool Supports(bool snap, string? decisionModel) => decisionModel switch
    {
        null => !snap || CanUseSnap,
        "command-code-jev" => !snap && !string.IsNullOrWhiteSpace(commandKey),
        "opencode-go-jev" => !snap && !string.IsNullOrWhiteSpace(goKey),
        "jev" => !snap && CanUseJev,
        "snap" => CanUseSnap,
        _ => false
    };

    public Conversation Open(string project, ApprovalMode mode, bool snap, SandboxScope scope = SandboxScope.Workspace, string? decisionModel = null)
    {
        if (!Supports(snap, decisionModel)) throw new ArgumentException("Decision model unavailable or conflicting.");
        var tariff = Prices.GetValueOrDefault(decisionModel ?? (snap ? "snap" : ""));
        IDecisionModel? advisor = decisionModel == "command-code-jev" ? new CommandCodeDecision(client, commandKey!) :
            decisionModel == "opencode-go-jev" ? new OpenCodeDecision(client, goKey!) :
            decisionModel == "jev" ? new Jev(client, jevKey!) { InputPricePerMillion = tariff?.Input, OutputPricePerMillion = tariff?.Output } :
            snap || decisionModel == "snap" ? new Snap(client, snapKey!) { InputPricePerMillion = tariff?.Input, OutputPricePerMillion = tariff?.Output } : null;
        if (!Allows(scope)) throw new ArgumentException("Sandbox scope not enabled by host.");
        var sandbox = new Sandbox(scope, Environment.GetEnvironmentVariable("KELPIE_WORKSPACE"),
            allowHostAccess: scope == SandboxScope.FullAccess) { RepeatableGoalChecks = repeatableChecks };
        if (sandbox.Root != null && scope != SandboxScope.ReadOnly &&
            Environment.GetEnvironmentVariable("KELPIE_WORKTREES") is string directory)
            sandbox = new Sandbox(scope, sandbox.Root, allowHostAccess: scope == SandboxScope.FullAccess)
                { RepeatableGoalChecks = repeatableChecks, Trees = new WorkerTrees(sandbox.Root, directory) };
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
        var skills = Bindings.Load(grants, client);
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
            advisor, skills, sandbox, archive: archive) { ScriptDecisionAuthorization = authorization };
        if (Environment.GetEnvironmentVariable("KELPIE_DECISION_POLICY") is string json)
        {
            var policy = System.Text.Json.JsonSerializer.Deserialize<DecisionPolicy>(json,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
                { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow })
                ?? throw new ArgumentException("Expected decision policy.");
            policy.Validate();
            conversation.Agent.DefaultDecisionPolicy = policy;
        }
        return conversation;
    }
}
