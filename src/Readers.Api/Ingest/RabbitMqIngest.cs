using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using soft.square.net.Readers.Api.Hosting;
using soft.square.net.Readers.Contracts;

namespace soft.square.net.Readers.Api.Ingest;

/// <summary>Whether the consumer is attached to its queue (readiness).</summary>
public sealed class IngestState
{
    private volatile bool _consuming;

    public bool Consuming
    {
        get => _consuming;
        set => _consuming = value;
    }
}

/// <summary>
/// Consumes the queue <c>readers-api</c> with manual acks. A failed event waits in <c>readers-api.retry</c> and comes
/// back; after the last attempt, or at once when it can never be applied, it goes to <c>readers-api.dead</c>. While the
/// database is away nothing counts as an attempt: the event stays on the queue.
/// </summary>
public sealed class RabbitMqIngest(
    ConnectionFactory factory, IngestProcessor processor, IngestState state, IOptions<ReadersOptions> options,
    ILogger<RabbitMqIngest> log) : BackgroundService
{
    private const string AttemptHeader = "x-integration-attempt";
    private const string ErrorHeader = "x-integration-error";
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(5);

    private IngestOptions Options => options.Value.Ingest;
    private string RetryQueue => Options.Queue + ".retry";
    private string DeadQueue => Options.Queue + ".dead";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await ConsumeAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception e) { log.LogWarning(e, "The ingest consumer stopped; reconnecting"); }
            finally { state.Consuming = false; }

            try { await Task.Delay(Pause, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task ConsumeAsync(CancellationToken ct)
    {
        await using var connection = await factory.CreateConnectionAsync(ct);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: ct);
        await using var publish = await connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), ct);
        await DeclareAsync(channel, ct);
        await channel.BasicQosAsync(0, Options.Prefetch, global: false, ct);

        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.ChannelShutdownAsync += (_, _) => { closed.TrySetResult(); return Task.CompletedTask; };
        publish.ChannelShutdownAsync += (_, _) => { closed.TrySetResult(); return Task.CompletedTask; };
        connection.ConnectionShutdownAsync += (_, _) => { closed.TrySetResult(); return Task.CompletedTask; };

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, message) => OnReceivedAsync(channel, publish, message, ct);
        await channel.BasicConsumeAsync(Options.Queue, autoAck: false, consumer, ct);
        state.Consuming = true;
        log.LogInformation("Consuming {Queue}, bound to the exchange {Exchange} with {Key}",
            Options.Queue, Options.Exchange, Options.BindingKey);

        await closed.Task.WaitAsync(ct);
    }

    private async Task DeclareAsync(IChannel channel, CancellationToken ct)
    {
        await channel.ExchangeDeclareAsync(Options.Exchange, ExchangeType.Topic, durable: true, autoDelete: false, cancellationToken: ct);
        await channel.ExchangeDeclareAsync(Options.DeadLetterExchange, ExchangeType.Direct, durable: true, autoDelete: false, cancellationToken: ct);
        await channel.QueueDeclareAsync(Options.Queue, durable: true, exclusive: false, autoDelete: false, new Dictionary<string, object?>
        {
            ["x-dead-letter-exchange"] = Options.DeadLetterExchange,
            ["x-dead-letter-routing-key"] = Options.Queue
        }, cancellationToken: ct);
        await channel.QueueDeclareAsync(RetryQueue, durable: true, exclusive: false, autoDelete: false, new Dictionary<string, object?>
        {
            ["x-dead-letter-exchange"] = "",
            ["x-dead-letter-routing-key"] = Options.Queue
        }, cancellationToken: ct);
        await channel.QueueDeclareAsync(DeadQueue, durable: true, exclusive: false, autoDelete: false, cancellationToken: ct);
        await channel.QueueBindAsync(DeadQueue, Options.DeadLetterExchange, Options.Queue, cancellationToken: ct);
        await channel.QueueBindAsync(Options.Queue, Options.Exchange, Options.BindingKey, cancellationToken: ct);
    }

    private async Task OnReceivedAsync(IChannel channel, IChannel publish, BasicDeliverEventArgs message, CancellationToken ct)
    {
        // The delivery's buffer is only valid until the first await.
        var body = message.Body.ToArray();
        var properties = new BasicProperties(message.BasicProperties) { Persistent = true };
        var type = "unknown";
        try
        {
            IntegrationEnvelope envelope;
            try
            {
                envelope = IntegrationEnvelope.Parse(body);
                type = envelope.Type ?? type;
            }
            catch (JsonException e)
            {
                log.LogError(e, "Malformed event {MessageId}; dead-lettered", properties.MessageId);
                await DeadLetterAsync(channel, publish, message.DeliveryTag, properties, body, e, ct);
                Count("unknown", "invalid");
                return;
            }

            try
            {
                var result = await processor.ProcessAsync(envelope, ct);
                await channel.BasicAckAsync(message.DeliveryTag, multiple: false, ct);
                Count(type, result.ToString().ToLowerInvariant());
                log.LogInformation("Event {Id} ({Type}) of tenant {Tenant}: {Result}", envelope.Id, type, envelope.TenantId, result);
            }
            catch (InvalidEventException e)
            {
                log.LogError(e, "Event {Id} ({Type}) can never be applied; dead-lettered", envelope.Id, type);
                await DeadLetterAsync(channel, publish, message.DeliveryTag, properties, body, e, ct);
                Count(type, "invalid");
            }
            catch (Exception e) when (IsDatabaseAway(e))
            {
                log.LogWarning(e, "The database is unavailable; event {Id} goes back on the queue", envelope.Id);
                await Task.Delay(Pause, ct);
                await channel.BasicNackAsync(message.DeliveryTag, multiple: false, requeue: true, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                var headers = properties.Headers is { } existing ? new Dictionary<string, object?>(existing) : [];
                var attempt = Attempt(headers) + 1;
                headers[AttemptHeader] = attempt;
                properties.Headers = headers;
                if (attempt < Options.MaxAttempts)
                {
                    headers[ErrorHeader] = Describe(e);
                    properties.Expiration = ((long)Options.RetryDelay.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
                    await publish.BasicPublishAsync("", RetryQueue, mandatory: true, properties, body, ct);
                    await channel.BasicAckAsync(message.DeliveryTag, multiple: false, ct);
                    log.LogWarning(e, "Event {Id} ({Type}) failed (attempt {Attempt} of {Max}); retrying", envelope.Id, type, attempt, Options.MaxAttempts);
                    Count(type, "retried");
                }
                else
                {
                    log.LogError(e, "Event {Id} ({Type}) failed {Attempt} times; dead-lettered", envelope.Id, type, attempt);
                    await DeadLetterAsync(channel, publish, message.DeliveryTag, properties, body, e, ct);
                    Count(type, "dead");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopping: not acknowledged, so the broker delivers it again.
        }
        catch (Exception e)
        {
            log.LogWarning(e, "Event {MessageId} was not acknowledged; the broker delivers it again", properties.MessageId);
            await channel.CloseAsync(CancellationToken.None);
        }
    }

    private async Task DeadLetterAsync(IChannel channel, IChannel publish, ulong deliveryTag, BasicProperties properties,
        byte[] body, Exception reason, CancellationToken ct)
    {
        var headers = properties.Headers is { } existing ? new Dictionary<string, object?>(existing) : [];
        headers[ErrorHeader] = Describe(reason);
        properties.Headers = headers;
        properties.Expiration = null;
        await publish.BasicPublishAsync(Options.DeadLetterExchange, Options.Queue, mandatory: true, properties, body, ct);
        await channel.BasicAckAsync(deliveryTag, multiple: false, ct);
    }

    private static bool IsDatabaseAway(Exception e)
    {
        for (var current = e; current is not null; current = current.InnerException)
            if (current is NpgsqlException { IsTransient: true }) return true;
        return false;
    }

    private static string Describe(Exception e)
    {
        var text = $"{e.GetType().Name}: {e.Message}";
        return text.Length <= 500 ? text : text[..500];
    }

    private static int Attempt(IDictionary<string, object?> headers) => headers.TryGetValue(AttemptHeader, out var value)
        ? value switch
        {
            int i => i,
            long l => (int)l,
            byte[] bytes when int.TryParse(Encoding.UTF8.GetString(bytes), out var parsed) => parsed,
            _ => 0
        }
        : 0;

    private static void Count(string type, string result) =>
        Telemetry.IngestEvents.Add(1,
            new KeyValuePair<string, object?>("type", type.StartsWith("readers.", StringComparison.Ordinal) && type.Length < 80 ? type : "other"),
            new KeyValuePair<string, object?>("result", result));
}
