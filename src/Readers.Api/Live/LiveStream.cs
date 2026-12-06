using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Options;
using soft.square.net.Readers.Api.Hosting;
using soft.square.net.Readers.Contracts;
using StackExchange.Redis;

namespace soft.square.net.Readers.Api.Live;

/// <summary>
/// The messages of the last <see cref="LiveOptions.Retention"/>, one Redis stream per tenant. A message's number is its
/// stream id (milliseconds and a counter) as one integer, so it stays safe in JavaScript and grows even after Redis
/// lost the stream.
/// </summary>
public sealed class LiveStream(IConnectionMultiplexer redis, TimeProvider time, IOptions<ReadersOptions> options)
{
    private const int CounterSpan = 1000;

    private static RedisKey Key(string tenant) => $"readers:live:{tenant}";

    private long OldestMilliseconds => time.GetUtcNow().Subtract(options.Value.Live.Retention).ToUnixTimeMilliseconds();

    /// <summary>Stores the message and returns it with its number.</summary>
    internal async Task<LiveMessage> AddAsync(string tenant, LivePush push)
    {
        var database = redis.GetDatabase();
        var id = (string)(await database.ExecuteAsync("XADD", Key(tenant), "MINID", "~",
            OldestMilliseconds.ToString(CultureInfo.InvariantCulture), "*",
            "message", JsonSerializer.Serialize(push.Message, IntegrationEnvelope.JsonOptions),
            "targets", string.Join(' ', push.Targets)))!;
        await database.KeyExpireAsync(Key(tenant), options.Value.Live.Retention);
        return push.Message with { Seq = Seq(id) };
    }

    /// <summary>Up to <paramref name="count"/> retained messages after the number, oldest first.</summary>
    internal async Task<IReadOnlyList<LivePush>> AfterAsync(string tenant, long after, int count)
    {
        // The stream is trimmed only when something is added, so the age is checked here too.
        var from = Math.Max(after, OldestMilliseconds * CounterSpan - 1);
        var entries = await redis.GetDatabase().StreamRangeAsync(Key(tenant),
            minId: string.Create(CultureInfo.InvariantCulture, $"({from / CounterSpan}-{from % CounterSpan}"), count: count);
        return entries.Select(e => new LivePush(
            JsonSerializer.Deserialize<LiveMessage>((string)e["message"]!, IntegrationEnvelope.JsonOptions)! with { Seq = Seq(e.Id!) },
            ((string)e["targets"]!).Split(' ', StringSplitOptions.RemoveEmptyEntries))).ToList();
    }

    private static long Seq(string id)
    {
        var dash = id.IndexOf('-');
        var milliseconds = long.Parse(id.AsSpan(0, dash), CultureInfo.InvariantCulture);
        var counter = long.Parse(id.AsSpan(dash + 1), CultureInfo.InvariantCulture);
        return milliseconds * CounterSpan + Math.Min(counter, CounterSpan - 1);
    }
}
