using Kelpie.Providers;
using Kelpie.Runtime;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseStaticWebAssets();
builder.WebHost.UseUrls("http://127.0.0.1:5248");
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddSingleton<Shared>();
builder.Services.AddSingleton(_ => new HttpClient { Timeout = TimeSpan.FromMinutes(20) });
builder.Services.AddSingleton(sp => new LocalCatalog(sp.GetRequiredService<HttpClient>(),
    Path.GetFullPath(Environment.GetEnvironmentVariable("KELPIE_CACHE") ?? ".kelpie")));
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
app.UseAntiforgery();
app.MapStaticAssets();
app.MapRazorComponents<Host.App>().AddInteractiveServerRenderMode();
app.MapSessions();
app.Run();
