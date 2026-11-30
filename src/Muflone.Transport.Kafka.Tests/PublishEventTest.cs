using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Muflone.Messages;
using Muflone.Messages.Events;
using Muflone.Transport.Kafka.Models;

namespace Muflone.Transport.Kafka.Tests;

public class PublishEventTest
{
    [Fact]
    public async Task Automatic_handler_receives_event_published_to_a_custom_topic()
    {
        // This producer owns the local mock cluster used by the transport's producer and consumer.
        var brokerConfig = new ProducerConfig();
        brokerConfig.Set("test.mock.num.brokers", "1");
        using var broker = new ProducerBuilder<string, byte[]>(brokerConfig).Build();
        using var adminClient = new DependentAdminClientBuilder(broker.Handle).Build();
        var brokerAddress = adminClient.GetMetadata(TimeSpan.FromSeconds(5)).Brokers.Single();

        var configuration = new KafkaConfiguration($"{brokerAddress.Host}:{brokerAddress.Port}", "topic-naming-test")
        {
            TopicNamingConvention = type => $"test.{type.Name.ToLowerInvariant()}.v1"
        };

        await PublishAndReceiveAsync(configuration);
    }

    [KafkaIntegrationTheory]
    [InlineData(KafkaSerializationFormat.Legacy)]
    [InlineData(KafkaSerializationFormat.Json)]
    [InlineData(KafkaSerializationFormat.Avro)]
    [InlineData(KafkaSerializationFormat.Protobuf)]
    public async Task Automatic_handler_receives_event_from_kafka(KafkaSerializationFormat format)
    {
        var configuration = KafkaIntegration.CreateConfiguration(format);

        await PublishAndReceiveAsync(configuration);
        await KafkaIntegration.AssertRegisteredSchemaAsync<OrderCreated>(configuration);
    }

    [KafkaSaslFact]
    public Task Automatic_handler_receives_event_over_Sasl() =>
        PublishAndReceiveAsync(KafkaIntegration.CreateSaslConfiguration());

    private static async Task PublishAndReceiveAsync(KafkaConfiguration configuration)
    {
        var loggerFactory = NullLoggerFactory.Instance;
        using var services = new ServiceCollection()
            .AddSingleton<ILoggerFactory>(loggerFactory)
            .AddMufloneTransportKafka(loggerFactory, configuration)
            .BuildServiceProvider();

        using var handler = new OrderHandler();
        var subscriber = services.GetRequiredService<IMessageSubscriber>();
        subscriber.RegisterHandlers(handler);

        var orderId = Guid.NewGuid();
        var order = new OrderCreated(new OrderId(orderId), orderId.ToString());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await services.GetRequiredService<IEventBus>().PublishAsync(order, timeout.Token);
        await subscriber.StartAsync(timeout.Token);
        try
        {
            var received = await handler.Received.Task.WaitAsync(timeout.Token);
            Assert.Equal(order.OrderNumber, received.OrderNumber);
        }
        finally
        {
            await subscriber.StopAsync();
        }
    }

    private sealed class OrderHandler() : DomainEventHandlerAsync<OrderCreated>(NullLoggerFactory.Instance)
    {
        public TaskCompletionSource<OrderCreated> Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task HandleAsync(OrderCreated message, CancellationToken cancellationToken = default)
        {
            Received.TrySetResult(message);
            return Task.CompletedTask;
        }
    }
}
