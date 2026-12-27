using ChronicleGate.Outbox;
using RabbitMQ.Client;
using Testcontainers.RabbitMq;
using Xunit;

namespace ChronicleGate.Outbox.Tests;

public sealed class RabbitMqOutboxTransportTests
{
    [Fact]
    public async Task RealBrokerConfirmsIsolatesAndRedeliversBeforeAcknowledgement()
    {
        await using var broker = new RabbitMqBuilder()
            .WithImage("rabbitmq:4.1-management")
            .Build();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await broker.StartAsync(deadline.Token);
        var endpoint = new Uri(broker.GetConnectionString());
        var a = new RabbitMqOutboxTransport(Guid.NewGuid(), endpoint);
        var b = new RabbitMqOutboxTransport(Guid.NewGuid(), endpoint);
        var ev = new OutboxEvent(Guid.NewGuid(), OutboxEventKind.StateChanged, Guid.NewGuid(),
            Guid.NewGuid(), null, DateTimeOffset.UtcNow);

        await a.PublishAsync(ev, deadline.Token);
        Assert.Equal(BrokerDeliveryResult.Empty,
            await b.ConsumeOneAsync((_, _) => throw new InvalidOperationException("Foreign callback"), deadline.Token));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            a.ConsumeOneAsync((_, _) => throw new InvalidOperationException("Simulated transaction failure"), deadline.Token));

        // Closing the failed channel must deliver its still-unacknowledged message on next attempt.
        Assert.Equal(BrokerDeliveryResult.Delivered, await a.ConsumeOneAsync((received, _) =>
        {
            Assert.Equal(ev, received);
            return Task.CompletedTask;
        }, deadline.Token));
        Assert.Equal(BrokerDeliveryResult.Empty,
            await a.ConsumeOneAsync((_, _) => throw new InvalidOperationException("Unexpected callback"), deadline.Token));

        // An explicit retry is allowed to duplicate this same event; receipt handling is at consumer boundary.
        await a.PublishAsync(ev, deadline.Token);
        Assert.Equal(BrokerDeliveryResult.Delivered, await a.ConsumeOneAsync((received, _) =>
        {
            Assert.Equal(ev.EventId, received.EventId);
            return Task.CompletedTask;
        }, deadline.Token));

        // Malformed data from a broker producer is discarded without invoking business code.
        var factory = new ConnectionFactory { Uri = endpoint };
        await using var connection = await factory.CreateConnectionAsync(cancellationToken: deadline.Token);
        await using var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
            deadline.Token);
        await channel.BasicPublishAsync(exchange: "", routingKey: a.QueueName, mandatory: true,
            basicProperties: new BasicProperties { ContentType = "application/json", MessageId = ev.EventId.ToString("D") },
            body: "not-json"u8.ToArray(), cancellationToken: deadline.Token);
        Assert.Equal(BrokerDeliveryResult.Rejected, await a.ConsumeOneAsync((_, _) =>
            throw new InvalidOperationException("Malformed callback"), deadline.Token));
        Assert.Equal(BrokerDeliveryResult.Empty, await a.ConsumeOneAsync((_, _) =>
            throw new InvalidOperationException("Malformed redelivery"), deadline.Token));
    }

    [Fact]
    public async Task InvalidIdentifiersAreRejectedBeforeBrokerNetworkAccess()
    {
        // This URI is never contacted: validation precedes opening a connection.
        var endpoint = new Uri("amqp://127.0.0.1:1");
        Assert.Throws<ArgumentException>(() => new RabbitMqOutboxTransport(Guid.Empty, endpoint));
        var transport = new RabbitMqOutboxTransport(Guid.NewGuid(), endpoint);
        var invalid = new OutboxEvent(Guid.Empty, OutboxEventKind.StateChanged, Guid.NewGuid(),
            Guid.NewGuid(), null, DateTimeOffset.UtcNow);
        await Assert.ThrowsAsync<ArgumentException>(() => transport.PublishAsync(invalid));
    }
}
