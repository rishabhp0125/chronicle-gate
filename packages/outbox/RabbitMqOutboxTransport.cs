using System.Text.Json;
using System.Text.Json.Serialization;
using RabbitMQ.Client;

namespace ChronicleGate.Outbox;

/// <summary>A bounded, workspace-scoped, at-least-once delivery transport.
/// Callers must supply an operator-approved workspace and broker endpoint, never request data.</summary>
public sealed class RabbitMqOutboxTransport
{
    private const int MaxMessageBytes = 1024;
    private static readonly JsonSerializerOptions WireOptions = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 8
    };
    private readonly Guid _workspaceId;
    private readonly ConnectionFactory _factory;
    public string QueueName { get; }

    public RabbitMqOutboxTransport(Guid workspaceId, Uri brokerUri)
    {
        if (workspaceId == Guid.Empty) throw new ArgumentException("Workspace is required.", nameof(workspaceId));
        ArgumentNullException.ThrowIfNull(brokerUri);
        if (brokerUri.Scheme is not ("amqp" or "amqps"))
            throw new ArgumentException("An AMQP endpoint is required.", nameof(brokerUri));
        _workspaceId = workspaceId;
        QueueName = $"cg.outbox.v1.{workspaceId:N}";
        _factory = new ConnectionFactory
        {
            Uri = brokerUri,
            AutomaticRecoveryEnabled = false,
            RequestedConnectionTimeout = TimeSpan.FromSeconds(5),
            ContinuationTimeout = TimeSpan.FromSeconds(5)
        };
    }

    /// <summary>Returns only after a mandatory, tracked publisher confirmation.
    /// A thrown exception is not a positive acknowledgement; the outbox claim must remain retryable.</summary>
    public async Task PublishAsync(OutboxEvent value, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!IsValid(value)) throw new ArgumentException("Invalid event.", nameof(value));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new WireEvent(_workspaceId, value), WireOptions);
        if (bytes.Length > MaxMessageBytes) throw new ArgumentException("Event is too large.", nameof(value));
        using var deadline = Deadline(cancellationToken);
        await using var connection = await _factory.CreateConnectionAsync(cancellationToken: deadline.Token);
        await using var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
            deadline.Token);
        await DeclareAsync(channel, deadline.Token);
        await channel.BasicPublishAsync(exchange: "", routingKey: QueueName, mandatory: true,
            basicProperties: new BasicProperties
            {
                Persistent = true,
                ContentType = "application/json",
                MessageId = value.EventId.ToString("D")
            }, body: bytes, cancellationToken: deadline.Token);
    }

    /// <summary>Reads at most one delivery. The handler must commit its receipt and durable effect
    /// before returning successfully. Handler failures propagate and leave the message unacknowledged.</summary>
    public Task<BrokerDeliveryResult> ConsumeOneAsync(
        Func<OutboxEvent, CancellationToken, Task> handle, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        return ConsumeOneValidatedAsync(async (value, ct) =>
        {
            await handle(value, ct);
            return true;
        }, cancellationToken);
    }

    // Trusted internal consumer can reject a syntactically valid message that does not
    // match persisted metadata. A database error still propagates (never drop on outage).
    internal async Task<BrokerDeliveryResult> ConsumeOneValidatedAsync(
        Func<OutboxEvent, CancellationToken, Task<bool>> handle, CancellationToken cancellationToken)
    {
        using var deadline = Deadline(cancellationToken);
        await using var connection = await _factory.CreateConnectionAsync(cancellationToken: deadline.Token);
        await using var channel = await connection.CreateChannelAsync(cancellationToken: deadline.Token);
        await DeclareAsync(channel, deadline.Token);
        var delivery = await channel.BasicGetAsync(QueueName, autoAck: false, cancellationToken: deadline.Token);
        if (delivery is null) return BrokerDeliveryResult.Empty;
        WireEvent? wire = null;
        if (delivery.Body.Length <= MaxMessageBytes && delivery.BasicProperties.ContentType == "application/json")
        {
            try { wire = JsonSerializer.Deserialize<WireEvent>(delivery.Body.Span, WireOptions); }
            catch (JsonException) { }
        }
        if (wire?.Event is not { } value || wire.WorkspaceId != _workspaceId
            || !IsValid(value) || delivery.BasicProperties.MessageId != value.EventId.ToString("D"))
        {
            await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false, cancellationToken: deadline.Token);
            return BrokerDeliveryResult.Rejected;
        }
        if (!await handle(value, deadline.Token))
        {
            await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false, cancellationToken: deadline.Token);
            return BrokerDeliveryResult.Rejected;
        }
        await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, cancellationToken: deadline.Token);
        return BrokerDeliveryResult.Delivered;
    }

    private async Task DeclareAsync(IChannel channel, CancellationToken ct) =>
        await channel.QueueDeclareAsync(QueueName, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                ["x-max-length"] = 1000,
                ["x-max-length-bytes"] = 2 * 1024 * 1024,
                ["x-overflow"] = "reject-publish"
            }, cancellationToken: ct);

    private static bool IsValid(OutboxEvent value) =>
        value.EventId != Guid.Empty && value.ResourceId != Guid.Empty && value.CorrelationId != Guid.Empty
        && value.CausationId != Guid.Empty && Enum.IsDefined(value.Kind) && value.OccurredAt != default && value.HasValidTraceContext();

    private static CancellationTokenSource Deadline(CancellationToken caller)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(caller);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        return deadline;
    }

    private sealed record WireEvent(Guid WorkspaceId, OutboxEvent Event);
}

public enum BrokerDeliveryResult { Empty, Delivered, Rejected }

