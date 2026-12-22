using System.Net;
using Kelpie.Providers;

internal sealed record SkyVoiceConfiguration(string Id, ILiveVoice Provider)
{
    internal static SkyVoiceConfiguration? Load(HttpClient http)
    {
        if (Environment.GetEnvironmentVariable("KELPIE_SKY_LOCAL_VOICE") is string address)
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out var origin) || origin.Scheme != "http" ||
                !IPAddress.TryParse(origin.IdnHost, out var ip) || !IPAddress.IsLoopback(ip) ||
                origin.PathAndQuery != "/" || origin.Fragment.Length != 0 || origin.UserInfo.Length != 0)
                throw new InvalidOperationException("Configure local Sky voice with an HTTP numeric loopback origin.");
            var realtime = new UriBuilder(origin) { Scheme = "ws", Path = "/v1/realtime", Query = "intent=transcription" };
            return new("local", new OpenAiLiveVoice(http, realtime.Uri, new(origin, "/v1/audio/speech"), null));
        }
        if (Environment.GetEnvironmentVariable("KELPIE_SKY_VOICE_API_KEY") is not { Length: > 0 } key) return null;
        return new("openai", new OpenAiLiveVoice(http, new("wss://api.openai.com/v1/realtime?intent=transcription"),
            new("https://api.openai.com/v1/audio/speech"), key));
    }
}
