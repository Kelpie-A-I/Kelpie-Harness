using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Kelpie.Runtime;

public static class RuntimeContract
{
    public const int Major = 1;
    public const int Minor = 0;
    public const int EventCapacity = 4096;
    public const string Instrumentation = "Kelpie.Runtime";
    internal static readonly ActivitySource Trace = new(Instrumentation, "1.0");
    private static readonly Meter Meter = new(Instrumentation, "1.0");
    internal static readonly Histogram<double> RunDuration = Meter.CreateHistogram<double>("kelpie.run.duration", "s");
    internal static readonly Counter<long> Gaps = Meter.CreateCounter<long>("kelpie.events.gaps");
    internal static readonly Counter<long> Tokens = Meter.CreateCounter<long>("kelpie.model.tokens", "{token}");
}
