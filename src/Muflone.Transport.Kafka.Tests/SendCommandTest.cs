using Microsoft.Extensions.Logging.Abstractions;
using Muflone.Messages.Commands;
using Muflone.Persistence;
using Muflone.Transport.Kafka.Consumers;
using Muflone.Transport.Kafka.Models;

namespace Muflone.Transport.Kafka.Tests;

public class SendCommandTest
{
    [KafkaIntegrationTheory]
    [InlineData(KafkaSerializationFormat.Legacy)]
    [InlineData(KafkaSerializationFormat.Json)]
    [InlineData(KafkaSerializationFormat.Avro)]
    [InlineData(KafkaSerializationFormat.Protobuf)]
    public async Task Explicit_consumer_receives_command_from_kafka(KafkaSerializationFormat format)
    {
        var configuration = KafkaIntegration.CreateConfiguration(format);

        await SendAndReceiveAsync(configuration);
        await KafkaIntegration.AssertRegisteredSchemaAsync<CreateOrder>(configuration);
    }

    [KafkaSaslFact]
    public Task Explicit_consumer_receives_command_over_Sasl() =>
        SendAndReceiveAsync(KafkaIntegration.CreateSaslConfiguration());

    private static async Task SendAndReceiveAsync(KafkaConfiguration configuration)
    {
        var loggerFactory = NullLoggerFactory.Instance;
        using var repository = new InMemoryRepository();
        using var handler = new OrderHandler(repository);
        using var bus = new ServiceBus(configuration, loggerFactory);
        await using var consumer = new OrderConsumer(repository, configuration, handler);

        var orderId = Guid.NewGuid();
        var command = new CreateOrder(new OrderId(orderId), orderId.ToString());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await bus.SendAsync(command, timeout.Token);
        await consumer.StartAsync(timeout.Token);

        var received = await handler.Received.Task.WaitAsync(timeout.Token);
        Assert.Equal(command.OrderNumber, received.OrderNumber);
    }

    private sealed class OrderConsumer(IRepository repository, KafkaConfiguration configuration, OrderHandler handler)
        : CommandConsumerBase<CreateOrder>(repository, configuration, NullLoggerFactory.Instance)
    {
        protected override ICommandHandlerAsync<CreateOrder> HandlerAsync => handler;
    }

    private sealed class OrderHandler(IRepository repository)
        : CommandHandlerAsync<CreateOrder>(repository, NullLoggerFactory.Instance)
    {
        public TaskCompletionSource<CreateOrder> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task HandleAsync(CreateOrder command, CancellationToken cancellationToken = default)
        {
            Received.TrySetResult(command);
            return Task.CompletedTask;
        }
    }
}
