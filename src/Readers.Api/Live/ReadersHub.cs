using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using soft.square.net.Readers.Api.Data;
using soft.square.net.Readers.Api.Hosting;
using soft.square.net.Readers.Api.Tenancy;

namespace soft.square.net.Readers.Api.Live;

/// <summary>
/// <c>/hubs/readers</c>: anonymous readers say what they follow and are told about it. They only follow and unfollow;
/// nothing a client sends reaches another client. The server keeps no follows: the client sends them again after a
/// reconnect and reads what it missed from <c>/v1/live/missed</c>.
/// </summary>
public sealed class ReadersHub(ReadersDbContext db, IOptions<ReadersOptions> options, TimeProvider time) : Hub
{
    public const string Path = "/hubs/readers";

    public const string UnknownError = "unknown";
    public const string LimitError = "limit";
    public const string RateError = "rate";

    private static readonly object StateKey = new();

    private sealed class Connection(string tenant, TokenBucketRateLimiter? calls) : IDisposable
    {
        public string Tenant => tenant;
        public TokenBucketRateLimiter? Calls => calls;
        public HashSet<string> Follows { get; } = new(StringComparer.Ordinal);
        public int Refused { get; set; }
        /// <summary>Runs while the connection follows nothing.</summary>
        public ITimer? Idle { get; set; }

        public void Dispose()
        {
            Idle?.Dispose();
            calls?.Dispose();
        }
    }

    private Connection State => (Connection)Context.Items[StateKey]!;

    public override async Task OnConnectedAsync()
    {
        if (Context.GetHttpContext()?.TenantOrNull() is not { } tenant)
        {
            Context.Abort();
            return;
        }
        var limits = options.Value;
        var state = new Connection(tenant.TenantId, !limits.RateLimit.Enabled
            ? null
            : new TokenBucketRateLimiter(new TokenBucketRateLimiterOptions
            {
                TokenLimit = Math.Max(1, limits.Live.CallBurst),
                TokensPerPeriod = Math.Max(1, limits.Live.CallsPerSecond),
                ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
        var context = Context;
        state.Idle = time.CreateTimer(_ => context.Abort(), null, limits.Live.IdleTimeout, Timeout.InfiniteTimeSpan);
        Context.Items[StateKey] = state;
        await base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        if (Context.Items.TryGetValue(StateKey, out var state)) ((Connection)state!).Dispose();
        return base.OnDisconnectedAsync(exception);
    }

    /// <summary>
    /// <c>breaking</c> (id null), <c>section</c>, <c>topic</c> (a concept id) or <c>author</c>. Only what a live post of
    /// the site is listed under can be followed.
    /// </summary>
    public async Task Follow(string kind, string? id)
    {
        var state = State;
        Throttle(state);
        var target = LiveTargets.Of(kind, id) ?? throw new HubException(UnknownError);
        if (state.Follows.Contains(target)) return;
        if (state.Follows.Count >= options.Value.Live.MaxFollows) throw new HubException(LimitError);
        if (!await ExistsAsync(state.Tenant, kind, id, Context.ConnectionAborted)) throw new HubException(UnknownError);

        await Groups.AddToGroupAsync(Context.ConnectionId, LiveTargets.Group(state.Tenant, target), Context.ConnectionAborted);
        state.Follows.Add(target);
        state.Idle?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public async Task Unfollow(string kind, string? id)
    {
        var state = State;
        Throttle(state);
        if (LiveTargets.Of(kind, id) is not { } target || !state.Follows.Remove(target)) return;
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, LiveTargets.Group(state.Tenant, target), Context.ConnectionAborted);
        if (state.Follows.Count == 0) state.Idle?.Change(options.Value.Live.IdleTimeout, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Calls over the rate are refused; a connection that keeps on is closed.</summary>
    private void Throttle(Connection state)
    {
        if (state.Calls is not { } calls) return;
        using var lease = calls.AttemptAcquire();
        if (lease.IsAcquired) return;
        if (++state.Refused >= options.Value.Live.MaxRefusedCalls) Context.Abort();
        throw new HubException(RateError);
    }

    private Task<bool> ExistsAsync(string tenant, string kind, string? id, CancellationToken ct)
    {
        if (kind == LiveTargets.Breaking) return Task.FromResult(true);
        if (kind == LiveTargets.Section) return db.Documents.AnyAsync(d => d.TenantId == tenant && d.SectionId == id, ct);
        // A topic is a concept id, written as ingest writes keyword tags.
        if (kind == LiveTargets.Topic
            && !(int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var concept)
                 && concept.ToString(CultureInfo.InvariantCulture) == id))
            return Task.FromResult(false);
        var tag = kind == LiveTargets.Topic ? DocumentTagRow.Keyword : DocumentTagRow.Author;
        return db.DocumentTags.AnyAsync(t => t.TenantId == tenant && t.Kind == tag && t.RefId == id, ct);
    }
}
