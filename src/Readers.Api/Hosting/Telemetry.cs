using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace soft.square.net.Readers.Api.Hosting;

public static class Telemetry
{
    public const string Name = "soft.square.net.Readers";

    public static readonly ActivitySource Activities = new(Name);
    private static readonly Meter Meter = new(Name);

    public static readonly Counter<long> IngestEvents =
        Meter.CreateCounter<long>("readers.ingest.events", description: "Events taken from the broker, by type and result.");
}
