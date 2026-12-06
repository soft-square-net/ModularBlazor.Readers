using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using soft.square.net.Readers.Api.Ingest;
using soft.square.net.Readers.Api.Live;
using soft.square.net.Readers.Contracts;
using StackExchange.Redis;
using static soft.square.net.Readers.Api.Tests.TestSite;

namespace soft.square.net.Readers.Api.Tests;

/// <summary>R3: the hub, the messages, catching up and the limits. The apps listen on real sockets.</summary>
public sealed class LiveTests(Containers containers)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ReadersApp Replica(params (string Key, string Value)[] settings)
    {
        var app = new ReadersApp(containers, settings.ToDictionary(s => s.Key, s => s.Value));
        app.UseKestrel(0);
        app.StartServer();
        return app;
    }

    private static Uri Address(ReadersApp app) => app.ClientOptions.BaseAddress;

    /// <summary>A reader's connection: what arrives is queued.</summary>
    private sealed class Reader : IAsyncDisposable
    {
        private readonly Channel<LiveMessage> _messages = Channel.CreateUnbounded<LiveMessage>();
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _resync = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HubConnection Connection { get; private set; } = null!;
        public Task Closed => _closed.Task;

        public static async Task<Reader> ConnectAsync(ReadersApp app, string host, string? origin = null)
        {
            var reader = new Reader();
            reader.Connection = new HubConnectionBuilder()
                .WithUrl(new Uri(Address(app), ReadersHub.Path), o =>
                {
                    o.Transports = HttpTransportType.WebSockets;
                    o.SkipNegotiation = true;
                    o.Headers[ReadersHostHeader] = host;
                    if (origin is not null) o.Headers["Origin"] = origin;
                })
                .Build();
            reader.Connection.On<LiveMessage>(LiveMessage.ClientMethod, m => reader._messages.Writer.TryWrite(m));
            reader.Connection.On("resync", () => reader._resync.TrySetResult());
            reader.Connection.Closed += _ =>
            {
                reader._closed.TrySetResult();
                return Task.CompletedTask;
            };
            try { await reader.Connection.StartAsync(Ct); }
            catch
            {
                await reader.Connection.DisposeAsync();
                throw;
            }
            return reader;
        }

        /// <summary>Completes when the server asks to read what was missed.</summary>
        public Task Resync => _resync.Task;

        public Task FollowAsync(string kind, string? id = null) => Connection.InvokeAsync("Follow", kind, id, Ct);

        public Task UnfollowAsync(string kind, string? id = null) => Connection.InvokeAsync("Unfollow", kind, id, Ct);

        public async Task<LiveMessage> NextAsync() =>
            await _messages.Reader.ReadAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(15), Ct);

        public async Task NothingAsync()
        {
            await Task.Delay(700, Ct);
            Assert.False(_messages.Reader.TryRead(out var message), $"Unexpected: {message}");
        }

        public ValueTask DisposeAsync() => Connection.DisposeAsync();
    }

    private const string ReadersHostHeader = "X-Readers-Site";

    private static BreakingNews Breaking(string publicId, string culture = "en", string title = "Breaking: the cup",
        DateTimeOffset? sentAt = null) =>
        new(Guid.NewGuid().ToString("n"), publicId, culture, title, $"https://news.example.test/news/{publicId}",
            sentAt ?? DateTimeOffset.UtcNow, "A. Editor");

    private static Task<IngestResult> BreakAsync(TestSite site, BreakingNews news) =>
        site.SendAsync(ReaderEventTypes.Breaking, news);

    private static async Task<JsonElement> MissedAsync(TestSite site, long after = 0, string query = "") =>
        await site.JsonAsync($"/v1/live/missed?after={after}{query}");

    private static string[] Ids(JsonElement missed) =>
        missed.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("publicId").GetString()!).ToArray();

    private static async Task<string> RefusalAsync(Task call) => (await Assert.ThrowsAsync<HubException>(() => call)).Message;

    [Fact]
    public async Task Breaking_news_reaches_the_readers_of_both_replicas_and_no_other_site()
    {
        await using var first = Replica();
        await using var second = Replica();
        var site = await CreateAsync(first);
        var other = await CreateAsync(first);
        await using var here = await Reader.ConnectAsync(first, site.Host);
        await using var there = await Reader.ConnectAsync(second, site.Host);
        await using var elsewhere = await Reader.ConnectAsync(second, other.Host);
        await using var silent = await Reader.ConnectAsync(second, site.Host);
        await here.FollowAsync("breaking");
        await there.FollowAsync("breaking");
        await elsewhere.FollowAsync("breaking");

        Assert.Equal(IngestResult.Applied, await BreakAsync(site, Breaking("p_b1", title: "عاجل: الفريق يفوز")));

        var one = await here.NextAsync();
        var two = await there.NextAsync();
        Assert.Equal(one, two);
        Assert.Equal(("breaking", "p_b1", "en", "عاجل: الفريق يفوز"), (one.Type, one.PublicId, one.Culture, one.Title));
        Assert.Equal("https://news.example.test/news/p_b1", one.Url);
        Assert.True(one.Seq > 0);
        await elsewhere.NothingAsync();
        await silent.NothingAsync();
        await here.NothingAsync();

        var missed = await site.TextAsync("/v1/live/missed?after=0");
        Assert.DoesNotContain("A. Editor", missed);
        Assert.Empty(Ids(await MissedAsync(other)));
    }

    [Fact]
    public async Task After_the_backplane_was_lost_readers_are_asked_to_catch_up()
    {
        await using var app = Replica();
        var site = await CreateAsync(app);
        await using var reader = await Reader.ConnectAsync(app, site.Host);
        await reader.FollowAsync("breaking");

        await using (var redis = await ConnectionMultiplexer.ConnectAsync(containers.Redis + ",allowAdmin=true"))
            await redis.GetServers()[0].ExecuteAsync("CLIENT", "KILL", "TYPE", "pubsub");

        await reader.Resync.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.False(reader.Closed.IsCompleted);
        await BreakAsync(site, Breaking("p_after"));
        Assert.Equal("p_after", (await reader.NextAsync()).PublicId);
    }

    [Fact]
    public async Task Followers_are_told_of_a_new_post_once_and_of_its_breaking_news()
    {
        await using var app = Replica();
        var site = await CreateAsync(app);
        // Something to follow.
        await site.UpsertAsync(Document("p_old", publishedAt: DateTimeOffset.UtcNow.AddDays(-30)));
        await using var section = await Reader.ConnectAsync(app, site.Host);
        await using var topic = await Reader.ConnectAsync(app, site.Host);
        await using var author = await Reader.ConnectAsync(app, site.Host);
        await using var breaking = await Reader.ConnectAsync(app, site.Host);
        await section.FollowAsync("section", "u-12");
        await topic.FollowAsync("topic", "40");
        await author.FollowAsync("author", "a-9");
        await breaking.FollowAsync("breaking");

        await site.UpsertAsync(Document("p_new", version: 1));
        foreach (var reader in new[] { section, topic, author })
        {
            var message = await reader.NextAsync();
            Assert.Equal(("published", "p_new", "News"), (message.Type, message.PublicId, message.Kind));
            Assert.Equal($"https://{site.Host}/news/p_new-en", message.Url);
        }
        await breaking.NothingAsync();

        // An edit, an old post sent for the first time, and a return after a removal are not news.
        await site.UpsertAsync(Document("p_new", version: 2, title: "Edited"));
        await site.UpsertAsync(Document("p_older", publishedAt: DateTimeOffset.UtcNow.AddDays(-2)));
        await site.RemoveAsync("p_new", 3);
        await site.UpsertAsync(Document("p_new", version: 4));
        await section.NothingAsync();

        await topic.UnfollowAsync("topic", "40");
        await BreakAsync(site, Breaking("p_new"));
        Assert.Equal("breaking", (await breaking.NextAsync()).Type);
        Assert.Equal("breaking", (await section.NextAsync()).Type);
        Assert.Equal("breaking", (await author.NextAsync()).Type);
        await topic.NothingAsync();
    }

    [Fact]
    public async Task A_reader_who_comes_back_reads_what_was_missed()
    {
        await using var app = Replica();
        var site = await CreateAsync(app);
        await site.UpsertAsync(Document("p_old", publishedAt: DateTimeOffset.UtcNow.AddDays(-30)));

        long seen;
        await using (var reader = await Reader.ConnectAsync(app, site.Host))
        {
            await reader.FollowAsync("breaking");
            await BreakAsync(site, Breaking("p_seen"));
            seen = (await reader.NextAsync()).Seq;
        }

        await site.UpsertAsync(Document("p_published"));
        await BreakAsync(site, Breaking("p_en"));
        await BreakAsync(site, Breaking("p_ar", "ar"));
        await site.UpsertAsync(Document("p_gone"));
        await BreakAsync(site, Breaking("p_gone"));
        await site.RemoveAsync("p_gone", 2);

        var missed = await MissedAsync(site, seen);
        Assert.Equal(["p_published", "p_en", "p_ar"], Ids(missed));
        Assert.False(missed.GetProperty("more").GetBoolean());
        var sequence = missed.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("seq").GetInt64()).ToArray();
        Assert.Equal(sequence.Order(), sequence);
        Assert.All(sequence, s => Assert.True(s > seen && s < 1L << 53));
        // The removed post's messages are passed over, not asked for again.
        var latest = missed.GetProperty("latest").GetInt64();
        Assert.True(latest > sequence[^1]);
        Assert.Empty(Ids(await MissedAsync(site, latest)));

        Assert.Equal(["p_en", "p_ar"], Ids(await MissedAsync(site, seen, "&follow=breaking")));
        Assert.Equal(["p_published"], Ids(await MissedAsync(site, seen, "&follow=section:u-12&follow=topic:999")));
        Assert.Equal(["p_ar"], Ids(await MissedAsync(site, seen, "&culture=ar-EG")));

        var page = await MissedAsync(site, seen, "&take=1");
        Assert.Equal(["p_published"], Ids(page));
        Assert.True(page.GetProperty("more").GetBoolean());
        Assert.Equal(["p_en", "p_ar"], Ids(await MissedAsync(site, page.GetProperty("latest").GetInt64())));

        var response = await site.GetAsync("/v1/live/missed");
        Assert.Equal("no-store", response.Header("Cache-Control"));
        Assert.Equal(HttpStatusCode.BadRequest, await site.StatusAsync("/v1/live/missed?follow=everything"));
        Assert.Equal(HttpStatusCode.BadRequest, await site.StatusAsync("/v1/live/missed?after=-1"));
        Assert.Equal(HttpStatusCode.BadRequest, await site.StatusAsync("/v1/live/missed?after=abc"));
    }

    [Fact]
    public async Task Late_news_news_of_a_removed_post_and_a_second_delivery_are_not_sent()
    {
        var site = await CreateAsync(containers.App);
        Assert.Equal(IngestResult.Stale, await BreakAsync(site, Breaking("p_late", sentAt: DateTimeOffset.UtcNow.AddDays(-2))));
        await site.UpsertAsync(Document("p_gone"));
        await site.RemoveAsync("p_gone", 2);
        Assert.Equal(IngestResult.Stale, await BreakAsync(site, Breaking("p_gone")));

        var id = Guid.NewGuid();
        var news = Breaking("p_once", title: new string('x', 299) + "😀 and more");
        Assert.Equal(IngestResult.Applied, await site.SendAsync(ReaderEventTypes.Breaking, news, id: id));
        Assert.Equal(IngestResult.Duplicate, await site.SendAsync(ReaderEventTypes.Breaking, news, id: id));

        var items = (await MissedAsync(site)).GetProperty("items").EnumerateArray()
            .Where(i => i.GetProperty("type").GetString() == "breaking").ToList();
        var item = Assert.Single(items);
        Assert.Equal(new string('x', 299), item.GetProperty("title").GetString());

        await Assert.ThrowsAsync<InvalidEventException>(() =>
            BreakAsync(site, Breaking("p_bad") with { Url = "javascript:alert(1)" }));
    }

    [Fact]
    public async Task Messages_older_than_the_retention_are_not_read_again()
    {
        await using var app = Replica(("Readers:Live:Retention", "00:00:02"));
        var site = await CreateAsync(app);
        await BreakAsync(site, Breaking("p_short"));
        await Task.Delay(TimeSpan.FromSeconds(3), Ct);

        Assert.Empty(Ids(await MissedAsync(site)));
    }

    [Fact]
    public async Task Only_what_the_site_publishes_can_be_followed_and_only_so_much()
    {
        await using var app = Replica(("Readers:Live:MaxFollows", "3"));
        var site = await CreateAsync(app);
        var other = await CreateAsync(app);
        await site.UpsertAsync(Document("p_1"));
        await other.UpsertAsync(Document("p_2") with { Section = new ReaderRef("u-other", "Other") });
        await using var reader = await Reader.ConnectAsync(app, site.Host);

        foreach (var (kind, id) in new (string, string?)[]
                 {
                     ("section", "u-other"), ("section", "u-none"), ("topic", "41"), ("topic", "040"), ("topic", "a-9"),
                     ("author", "40"), ("category", "c-3"), ("breaking", "u-12"), ("section", null), ("section", "a,b")
                 })
            Assert.Contains("unknown", await RefusalAsync(reader.FollowAsync(kind, id)));

        await reader.FollowAsync("section", "u-12");
        await reader.FollowAsync("topic", "40");
        await reader.FollowAsync("author", "a-9");
        await reader.FollowAsync("author", "a-9");
        Assert.Contains("limit", await RefusalAsync(reader.FollowAsync("breaking")));
        await reader.UnfollowAsync("author", "a-9");
        await reader.FollowAsync("breaking");

        // A client can only follow and unfollow: there is nothing that reaches another client.
        await Assert.ThrowsAsync<HubException>(() => reader.Connection.InvokeAsync(LiveMessage.ClientMethod, "hello", Ct));
        await Assert.ThrowsAsync<HubException>(() => reader.Connection.InvokeAsync("SendAsync", "hello", Ct));
    }

    [Fact]
    public async Task One_address_gets_only_so_many_connections()
    {
        await using var app = Replica(("Readers:Live:ConnectionsPerIp", "3"));
        var site = await CreateAsync(app);
        var open = new List<Reader>();
        for (var i = 0; i < 3; i++) open.Add(await Reader.ConnectAsync(app, site.Host));

        var refused = await Assert.ThrowsAnyAsync<Exception>(() => Reader.ConnectAsync(app, site.Host));
        Assert.Contains("429", refused.ToString());

        // A closed connection frees its place.
        await open[0].DisposeAsync();
        Reader? again = null;
        for (var i = 0; again is null; i++)
        {
            try { again = await Reader.ConnectAsync(app, site.Host); }
            catch when (i < 50) { await Task.Delay(100, Ct); }
        }
        open.Add(again);
        foreach (var reader in open.Skip(1)) await reader.DisposeAsync();
    }

    [Fact]
    public async Task A_flood_of_calls_is_refused_and_then_cut_off()
    {
        await using var app = Replica(("Readers:Live:CallBurst", "5"), ("Readers:Live:CallsPerSecond", "1"),
            ("Readers:Live:MaxRefusedCalls", "3"));
        var site = await CreateAsync(app);
        await using var reader = await Reader.ConnectAsync(app, site.Host);

        var refusals = new List<string>();
        for (var i = 0; i < 30 && !reader.Closed.IsCompleted; i++)
        {
            try { await reader.FollowAsync("breaking"); }
            catch (Exception e) { refusals.Add(e.Message); }
        }

        Assert.Contains(refusals, m => m.Contains("rate"));
        await reader.Closed.WaitAsync(TimeSpan.FromSeconds(15), Ct);
    }

    [Fact]
    public async Task A_connection_that_follows_nothing_is_closed()
    {
        await using var app = Replica(("Readers:Live:IdleTimeout", "00:00:01"));
        var site = await CreateAsync(app);
        await using var idle = await Reader.ConnectAsync(app, site.Host);
        await using var following = await Reader.ConnectAsync(app, site.Host);
        await following.FollowAsync("breaking");

        await idle.Closed.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        await Task.Delay(TimeSpan.FromSeconds(1.5), Ct);
        Assert.False(following.Closed.IsCompleted);

        await following.UnfollowAsync("breaking");
        await following.Closed.WaitAsync(TimeSpan.FromSeconds(15), Ct);
    }

    [Fact]
    public async Task Only_the_sites_own_pages_may_connect()
    {
        await using var app = Replica();
        var site = await CreateAsync(app);

        await using (await Reader.ConnectAsync(app, site.Host, origin: "https://" + site.Host)) { }

        var refused = await Assert.ThrowsAnyAsync<Exception>(() =>
            Reader.ConnectAsync(app, site.Host, origin: "https://evil.example.test"));
        Assert.Contains("403", refused.ToString());
        refused = await Assert.ThrowsAnyAsync<Exception>(() => Reader.ConnectAsync(app, "unknown.example.test"));
        Assert.Contains("404", refused.ToString());

        // A page that calls a shared API host is known by its origin, and may negotiate.
        var preflight = await site.RequestAsync(HttpMethod.Options, "/hubs/readers/negotiate", null,
            ("Origin", "https://" + site.Host), ("Access-Control-Request-Method", "POST"),
            ("Access-Control-Request-Headers", "x-requested-with,x-signalr-user-agent"));
        Assert.Equal("https://" + site.Host, preflight.Header("Access-Control-Allow-Origin"));
        Assert.Equal("true", preflight.Header("Access-Control-Allow-Credentials"));
    }
}
