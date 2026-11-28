using System.Net;
using System.Text;
using RabbitMQ.Client;
using soft.square.net.Readers.Contracts;
using static soft.square.net.Readers.Api.Tests.TestSite;

namespace soft.square.net.Readers.Api.Tests;

public sealed class BrokerTests(Containers containers)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    // Behind a shovel, and bound to the on-prem broker's own exchange.
    [InlineData("readers")]
    [InlineData("integration")]
    public async Task Events_published_to_the_broker_reach_the_API_and_bad_ones_are_dead_lettered(string exchange)
    {
        var queue = $"readers-api-test-{exchange}";
        await using var app = new ReadersApp(containers, new()
        {
            ["ConnectionStrings:rabbitmq"] = containers.Rabbit,
            ["Readers:Ingest:Exchange"] = exchange,
            ["Readers:Ingest:Queue"] = queue,
            ["Readers:Ingest:DeadLetterExchange"] = $"{queue}.dlx",
            ["Readers:Ingest:MaxAttempts"] = "2",
            ["Readers:Ingest:RetryDelay"] = "00:00:00.200"
        });
        var site = new TestSite(app, "broker-" + exchange, $"{exchange}.broker.example.test");

        await using var connection = await new ConnectionFactory { Uri = new Uri(containers.Rabbit) }.CreateConnectionAsync(Ct);
        await using var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), Ct);
        await WaitAsync(async () => await site.StatusAsync("/health/ready") == HttpStatusCode.OK
                                    && (await site.TextAsync("/health/ready")) == "Healthy");

        async Task PublishAsync(string routingKey, byte[] body) => await channel.BasicPublishAsync(
            exchange, routingKey, mandatory: false, new BasicProperties { Persistent = true }, body, Ct);

        Task SendAsync(string type, object data) => PublishAsync(type, site.Envelope(type, data).ToUtf8Bytes());

        await SendAsync(ReaderEventTypes.SiteSettingsChanged,
            new SiteSettingsChanged([site.Host], "ar", ["ar", "en"], null, null));
        await SendAsync(ReaderEventTypes.DocumentUpserted, Document("p_bus", "ar"));
        await WaitAsync(async () => await site.StatusAsync("/v1/posts/p_bus?culture=ar") == HttpStatusCode.OK);

        await SendAsync(ReaderEventTypes.DocumentRemoved, new DocumentRemoved("p_bus", null, 2, "takedown"));
        await WaitAsync(async () => await site.StatusAsync("/v1/posts/p_bus?culture=ar") == HttpStatusCode.Gone);

        // Not readers.#: never queued.
        await PublishAsync("content.post-changed.v1", Encoding.UTF8.GetBytes("not even json"));
        // Malformed, and invalid: dead at once. A value Postgres cannot store fails every attempt: retried, then dead.
        await PublishAsync(ReaderEventTypes.DocumentUpserted, Encoding.UTF8.GetBytes("{ not json"));
        await SendAsync(ReaderEventTypes.DocumentUpserted, Document("p_bad", version: 0));
        await SendAsync(ReaderEventTypes.DocumentUpserted, Document("p_nul", title: "a\0b"));

        await WaitAsync(async () => await channel.MessageCountAsync($"{queue}.dead", Ct) == 3);
        Assert.Equal(0u, await channel.MessageCountAsync(queue, Ct));
        Assert.Equal(0u, await channel.MessageCountAsync($"{queue}.retry", Ct));
    }

    private static async Task WaitAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (!await condition())
        {
            Assert.True(DateTimeOffset.UtcNow < deadline, "Timed out.");
            await Task.Delay(100, Ct);
        }
    }
}
