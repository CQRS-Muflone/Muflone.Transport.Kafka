using System.Text;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Muflone.Messages;
using Muflone.Messages.Events;
using Muflone.Persistence;
using Muflone.Transport.Kafka.Consumers;
using Muflone.Transport.Kafka.Models;

namespace Muflone.Transport.Kafka.Tests;

public class DeadLetterTest
{
    public enum DeadLetterState { Disabled, Available, MissingTopic }

    [KafkaIntegrationTheory]
    [InlineData(DeadLetterState.Disabled)]
    [InlineData(DeadLetterState.Available)]
    [InlineData(DeadLetterState.MissingTopic)]
    public async Task Advances_the_source_offset_only_after_processing_or_confirmed_dead_letter_delivery(DeadLetterState state)
    {
        var configuration = KafkaIntegration.CreateConfiguration(KafkaSerializationFormat.Legacy);
        var sourceTopic = configuration.GetTopicName(typeof(OrderCreated));
        var deadLetterTopic = $"{sourceTopic}.dead-letter";
        if (state != DeadLetterState.Disabled)
            configuration.DeadLetterTopic = deadLetterTopic;

        var topics = new List<TopicSpecification> { SinglePartitionTopic(sourceTopic) };
        if (state == DeadLetterState.Available)
            topics.Add(SinglePartitionTopic(deadLetterTopic));

        using var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = configuration.BootstrapServers }).Build();
        await admin.CreateTopicsAsync(topics, new CreateTopicsOptions { RequestTimeout = TimeSpan.FromSeconds(10) });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var first = await CreateMessageAsync("first", timeout.Token);
        var failed = await CreateMessageAsync("failed", timeout.Token);
        var next = await CreateMessageAsync("next", timeout.Token);
        using var producer = new ProducerBuilder<string, byte[]>(new ProducerConfig { BootstrapServers = configuration.BootstrapServers }).Build();
        foreach (var message in new[] { first, failed, next })
            await producer.ProduceAsync(sourceTopic, message, timeout.Token);

        using var services = new ServiceCollection().BuildServiceProvider();
        var subscriber = new TestSubscriber(services, configuration);
        using var handler = new OrderHandler(fail: true);
        subscriber.RegisterHandlers(handler);
        await subscriber.StartAsync(timeout.Token);
        try
        {
            var milestone = state == DeadLetterState.Available ? handler.NextReceived.Task : subscriber.Worker;
            await milestone.WaitAsync(timeout.Token);
        }
        finally
        {
            await subscriber.StopAsync();
        }

        var sourcePartition = new TopicPartition(sourceTopic, new Partition(0));
        using var probe = new ConsumerBuilder<string, byte[]>(new ConsumerConfig
        {
            BootstrapServers = configuration.BootstrapServers,
            GroupId = $"{configuration.GroupId}.{nameof(OrderCreated)}",
            EnableAutoCommit = false
        }).Build();

        if (state == DeadLetterState.Available)
        {
            Assert.Equal(["first", "failed", "failed", "failed", "next"], handler.Attempts);
            Assert.Equal(3L, ReadCommittedOffset());

            probe.Assign(new TopicPartitionOffset(deadLetterTopic, new Partition(0), Offset.Beginning));
            var deadLetter = probe.Consume(timeout.Token).Message;
            Assert.Equal(failed.Key, deadLetter.Key);
            Assert.Equal(failed.Value, deadLetter.Value);
            Assert.Equal(failed.Headers.GetLastBytes("test-header"), deadLetter.Headers.GetLastBytes("test-header"));
            Assert.Equal(sourceTopic, ReadHeader("muflone-dlq-source-topic"));
            Assert.Equal("0", ReadHeader("muflone-dlq-source-partition"));
            Assert.Equal("1", ReadHeader("muflone-dlq-source-offset"));
            Assert.Equal(typeof(InvalidOperationException).FullName, ReadHeader("muflone-dlq-error-type"));

            string ReadHeader(string key) => Encoding.UTF8.GetString(deadLetter.Headers.GetLastBytes(key));
            return;
        }

        Assert.Equal(["first", "failed", "failed", "failed"], handler.Attempts);
        Assert.Equal(1L, ReadCommittedOffset());

        var restarted = new KafkaSubscriber(NullLoggerFactory.Instance, services, configuration);
        using var recoveredHandler = new OrderHandler(fail: false);
        restarted.RegisterHandlers(recoveredHandler);
        await restarted.StartAsync(timeout.Token);
        try
        {
            await recoveredHandler.NextReceived.Task.WaitAsync(timeout.Token);
        }
        finally
        {
            await restarted.StopAsync();
        }

        Assert.Equal(["failed", "next"], recoveredHandler.Attempts);
        Assert.Equal(3L, ReadCommittedOffset());

        long ReadCommittedOffset() => probe.Committed([sourcePartition], TimeSpan.FromSeconds(5)).Single().Offset.Value;
    }

    private static TopicSpecification SinglePartitionTopic(string name) =>
        new() { Name = name, NumPartitions = 1, ReplicationFactor = 1 };

    private static async Task<Message<string, byte[]>> CreateMessageAsync(string orderNumber, CancellationToken cancellationToken)
    {
        var order = new OrderCreated(new OrderId(Guid.NewGuid()), orderNumber);
        var serialized = await new Serializer().SerializeAsync(order, cancellationToken);
        return new Message<string, byte[]>
        {
            Key = orderNumber,
            Value = Encoding.UTF8.GetBytes(serialized),
            Headers = new Headers { { "test-header", Encoding.UTF8.GetBytes(orderNumber) } }
        };
    }

    private sealed class TestSubscriber(IServiceProvider services, KafkaConfiguration configuration)
        : KafkaSubscriber(NullLoggerFactory.Instance, services, configuration)
    {
        public Task Worker { get; private set; } = null!;

        protected override async Task InitSubscriptionAsync(HandlerSubscription<KafkaSubscriptionChannel> handlerSubscription)
        {
            await base.InitSubscriptionAsync(handlerSubscription);
            Worker = handlerSubscription.Channel!.ConsumerTask!;
        }
    }

    private sealed class OrderHandler(bool fail) : DomainEventHandlerAsync<OrderCreated>(NullLoggerFactory.Instance)
    {
        public List<string> Attempts { get; } = [];
        public TaskCompletionSource NextReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task HandleAsync(OrderCreated message, CancellationToken cancellationToken = default)
        {
            Attempts.Add(message.OrderNumber);
            if (fail && message.OrderNumber == "failed")
                throw new InvalidOperationException("Handler failure");

            if (message.OrderNumber == "next")
                NextReceived.TrySetResult();

            return Task.CompletedTask;
        }
    }
}
