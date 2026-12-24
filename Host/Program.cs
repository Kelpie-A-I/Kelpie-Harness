using Kelpie.Providers;
using Kelpie.Runtime;

if (args.Length > 0 && args[0].StartsWith("--chatgpt-", StringComparison.Ordinal))
{
    Environment.ExitCode = await PlanCommand.RunAsync(args);
    return;
}
if (args is ["--import-checkpoints", var source])
{
    var destination = Environment.GetEnvironmentVariable("KELPIE_CHECKPOINTS")
        ?? throw new InvalidOperationException("Set KELPIE_CHECKPOINTS to a new private destination.");
    var workspace = Environment.GetEnvironmentVariable("KELPIE_WORKSPACE");
    var store = CheckpointStore.ForHost(destination, workspace);
    Console.WriteLine($"Imported {store.ImportLegacy(source, workspace)} sessions for review.");
    return;
}

var builder = WebApplication.CreateBuilder(args);
var console = Environment.GetEnvironmentVariable("KELPIE_DEV_CONSOLE") == "1";
if ((!console || new[] { "CMD_API_KEY", "OPENCODE_API_KEY", "KELPIE_PROFILES", "KELPIE_DECISION_PROFILES", "KELPIE_CHECKPOINTS", "KELPIE_SUBAGENT_PROFILES", "KELPIE_CONTROL_TARGETS", "KELPIE_SKY_VOICE_API_KEY", "KELPIE_SKY_LOCAL_VOICE", "KELPIE_ARCHIVE", "KELPIE_WORKSPACE", "KELPIE_VAULT_DIR", "KELPIE_VAULT_KEY", "KELPIE_VAULT_ENV", "KELPIE_VAULT_TOKEN", "KELPIE_ALLOW_HOST", "KELPIE_BINDINGS", "KELPIE_FILES", "TYPESAFE_API_KEY", "SUBQ_API_KEY", "KELPIE_API_KEY", "KELPIE_CODEX_QUOTA_ACCOUNT", "KELPIE_CODEX_QUOTA_BINARY" }.Any(name => Environment.GetEnvironmentVariable(name) != null)) &&
    Environment.GetEnvironmentVariable("KELPIE_SESSION_TOKEN") is not { Length: >= 32 })
    throw new InvalidOperationException("Configure a session token of at least 32 characters for the session API.");
if (console) builder.WebHost.UseStaticWebAssets();
builder.WebHost.UseUrls("http://127.0.0.1:5248");
if (console) builder.Services.AddRazorComponents().AddInteractiveServerComponents();
if (Environment.GetEnvironmentVariable("KELPIE_CHECKPOINTS") is string checkpoints)
    builder.Services.AddSingleton(CheckpointStore.ForHost(checkpoints, Environment.GetEnvironmentVariable("KELPIE_WORKSPACE")));
var codexQuotaAccount = Environment.GetEnvironmentVariable("KELPIE_CODEX_QUOTA_ACCOUNT");
var codexQuotaBinary = Environment.GetEnvironmentVariable("KELPIE_CODEX_QUOTA_BINARY");
if (codexQuotaAccount != null || codexQuotaBinary != null)
{
    if (codexQuotaAccount == null || codexQuotaBinary == null)
        throw new InvalidOperationException("Set both KELPIE_CODEX_QUOTA_ACCOUNT and KELPIE_CODEX_QUOTA_BINARY to enable Codex quota reads.");
    builder.Services.AddSingleton<ISubscriptionQuotaSource>(new CodexAppServerQuotaSource(codexQuotaAccount, codexQuotaBinary));
}
using var vault = VaultHost.Load();
builder.Services.AddSingleton(vault);
builder.Services.AddSingleton<Shared>();
builder.Services.AddSingleton<Master>();
builder.Services.AddSingleton(_ => new SubagentProfileStore(
    Environment.GetEnvironmentVariable("KELPIE_SUBAGENT_PROFILES") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "Kelpie", "Harness", "subagents"),
    Path.Combine(AppContext.BaseDirectory, "SubagentProfiles"), Environment.GetEnvironmentVariable("KELPIE_WORKSPACE")));
builder.Services.AddSingleton(_ => ControlConfiguration.Load());
builder.Services.AddSingleton<Configuration>();
builder.Services.AddSingleton(_ => new HttpClient(new HttpClientHandler
    { AllowAutoRedirect = false, UseCookies = false }) { Timeout = TimeSpan.FromMinutes(20) });
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
var app = builder.Build();
app.Use(async (context, next) =>
{
    if (context.Request.Host.Value != "127.0.0.1:5248" ||
        context.Request.Headers.Origin.Any(origin => origin != "http://127.0.0.1:5248"))
    {
        context.Response.StatusCode = 403;
        return;
    }
    await next();
});
if (console)
{
    app.UseAntiforgery();
    app.MapStaticAssets();
    app.MapRazorComponents<Host.App>().AddInteractiveServerRenderMode();
}
app.UseWebSockets();
app.MapGet("/health", () => Results.Ok(new { status = "ready" }));
app.MapSessions();
app.MapVault(vault);
app.Run();
