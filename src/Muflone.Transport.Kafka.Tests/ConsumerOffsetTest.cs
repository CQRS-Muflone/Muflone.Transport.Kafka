using System.Reflection;
using System.Text;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Muflone.Messages;
using Muflone.Messages.Events;
using Muflone.Persistence;
using Muflone.Transport.Kafka.Consumers;
using Muflone.Transport.Kafka.Models;

namespace Muflone.Transport.Kafka.Tests;

public class ConsumerOffsetTest
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Commits_only_after_the_first_message_succeeds(bool permanentFailure, bool registerByType)
    {
        var consumer = DispatchProxy.Create<IConsumer<string, byte[]>, ConsumerProxy>();
        var broker = (ConsumerProxy)(object)consumer;
        using var handler = new OrderHandler(permanentFailure);
        using var services = new ServiceCollection().AddSingleton(handler).BuildServiceProvider();
        var subscriber = new TestSubscriber(consumer, services);
        var serializer = new Serializer();

        foreach (var offset in new[] { 0, 1 })
        {
            var message = new OrderCreated(new OrderId(Guid.NewGuid()), offset.ToString());
            var payload = await serializer.SerializeAsync(message);
            broker.Records.Enqueue(new ConsumeResult<string, byte[]>
            {
                Topic = "ordercreated",
                Partition = new Partition(0),
                Offset = new Offset(offset),
                Message = new Message<string, byte[]> { Value = Encoding.UTF8.GetBytes(payload) }
            });
        }

        broker.EndOfRecords = subscriber.Channel.StoppingTokenSource.Cancel;
        IMessageSubscriber messageSubscriber = subscriber;
        if (registerByType)
            messageSubscriber.RegisterHandlers(typeof(OrderHandler));
        else
            messageSubscriber.RegisterHandlers(handler);
        await messageSubscriber.StartAsync(CancellationToken.None);
        try
        {
            await subscriber.Channel.ConsumerTask!.WaitAsync(TimeSpan.FromSeconds(5));

            if (permanentFailure)
            {
                Assert.Equal(["0", "0", "0"], handler.Attempts);
                Assert.Empty(broker.Commits);
                Assert.Single(broker.Records);
            }
            else
            {
                Assert.Equal(["0", "0", "1"], handler.Attempts);
                Assert.Equal([0L, 1L], broker.Commits);
            }
        }
        finally
        {
            await messageSubscriber.StopAsync();
        }
    }

    private sealed class TestSubscriber(IConsumer<string, byte[]> consumer, IServiceProvider services)
        : KafkaSubscriber(NullLoggerFactory.Instance, services, new KafkaConfiguration("localhost:9092", "test"))
    {
        public KafkaSubscriptionChannel Channel { get; } = new(consumer);

        protected override Task InitChannelAsync(HandlerSubscription<KafkaSubscriptionChannel> handlerSubscription)
        {
            handlerSubscription.Channel = Channel;
            return Task.CompletedTask;
        }
    }

    private sealed class OrderHandler(bool permanentFailure) : DomainEventHandlerAsync<OrderCreated>(NullLoggerFactory.Instance)
    {
        public List<string> Attempts { get; } = [];

        public override Task HandleAsync(OrderCreated message, CancellationToken cancellationToken = default)
        {
            Attempts.Add(message.OrderNumber);
            return message.OrderNumber == "0" && (permanentFailure || Attempts.Count == 1)
                ? Task.FromException(new InvalidOperationException("Handler failure"))
                : Task.CompletedTask;
        }
    }

    public class ConsumerProxy : DispatchProxy
    {
        public Queue<ConsumeResult<string, byte[]>> Records { get; } = new();
        public List<long> Commits { get; } = [];
        public Action? EndOfRecords { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            switch (targetMethod?.Name)
            {
                case nameof(IConsumer<string, byte[]>.Consume):
                    if (Records.TryDequeue(out var record))
                        return record;

                    EndOfRecords!();
                    ((CancellationToken)args![0]!).ThrowIfCancellationRequested();
                    throw new InvalidOperationException("Expected cancellation at the end of the test records.");
                case nameof(IConsumer<string, byte[]>.Commit):
                    Commits.Add(((ConsumeResult<string, byte[]>)args![0]!).Offset.Value);
                    return null;
                case nameof(IConsumer<string, byte[]>.Close):
                case nameof(IDisposable.Dispose):
                    return null;
                default:
                    throw new NotSupportedException(targetMethod?.Name);
            }
        }
    }
}
