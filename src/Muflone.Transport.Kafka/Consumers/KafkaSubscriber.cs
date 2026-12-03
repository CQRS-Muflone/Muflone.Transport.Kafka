using System.Reflection;
using Confluent.Kafka;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Muflone.Messages;
using Muflone.Messages.Commands;
using Muflone.Messages.Events;
using Muflone.Persistence;
using Muflone.Transport.Kafka.Models;
using Muflone.Transport.Kafka.Serialization;
using KafkaConsumerClient = Confluent.Kafka.IConsumer<string, byte[]>;

namespace Muflone.Transport.Kafka.Consumers;


public class KafkaSubscriber(
    ILoggerFactory loggerFactory,
    IServiceProvider serviceProvider,
    KafkaConfiguration configuration) : IMessageSubscriber
{
    private static readonly MethodInfo RegisterHandlerMethod = typeof(KafkaSubscriber)
        .GetMethod(nameof(RegisterHandler), BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly ILogger _logger = loggerFactory.CreateLogger<KafkaSubscriber>();
    private readonly IKafkaMessageSerializer _kafkaMessageSerializer = KafkaMessageSerializerFactory.Create(configuration, new Serializer());
    private readonly List<HandlerSubscription<KafkaSubscriptionChannel>> _subscriptions = [];

    public void RegisterHandlers(Type consumerType, HandlerConfiguration? configuration = null)
    {
        if (!consumerType.IsAssignableTo(typeof(IMessageHandlerAsync)))
            throw new NotSupportedException($"The consumer type must implement {nameof(IMessageHandlerAsync)} interface");

        RegisterHandlers(consumerType, null, configuration);
    }

    public void RegisterHandlers(IMessageHandlerAsync consumer, HandlerConfiguration? configuration = null) =>
        RegisterHandlers(consumer.GetType(), consumer, configuration);

    private void RegisterHandlers(Type consumerType, IMessageHandlerAsync? consumer, HandlerConfiguration? configuration)
    {
        foreach (var handlerInterface in consumerType.GetInterfaces())
        {
            if (!handlerInterface.IsGenericType)
                continue;

            var definition = handlerInterface.GetGenericTypeDefinition();
            var isCommand = definition == typeof(ICommandHandlerAsync<>);
            var isDomainEvent = definition == typeof(IDomainEventHandlerAsync<>);
            var isIntegrationEvent = definition == typeof(IIntegrationEventHandlerAsync<>);
            if (isCommand || isDomainEvent || isIntegrationEvent)
            {
                RegisterHandlerMethod.MakeGenericMethod(handlerInterface.GenericTypeArguments[0]).Invoke(this,
                    [consumerType, consumer, configuration, isCommand, isDomainEvent, isIntegrationEvent]);
            }
        }
    }

    // Muflone's base subscriber discards handler errors. Kafka needs them to decide whether to commit.
    private void RegisterHandler<TMessage>(Type consumerType, IMessageHandlerAsync? consumer,
        HandlerConfiguration? configuration, bool isCommand, bool isDomainEvent, bool isIntegrationEvent)
        where TMessage : class, IMessage
    {
        var serializer = configuration?.CustomMessageSerializer ?? new Serializer();
        _subscriptions.Add(new HandlerSubscription<KafkaSubscriptionChannel>(consumerType.Name, typeof(TMessage).Name,
            typeof(TMessage), configuration, HandleAsync, consumer is null, isCommand, isDomainEvent, isIntegrationEvent));

        async Task HandleAsync(string payload, CancellationToken token)
        {
            var message = await serializer.DeserializeAsync<TMessage>(payload, token).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"Kafka message could not be deserialized as '{typeof(TMessage).FullName}'.");

            if (consumer is IMessageHandlerAsync<TMessage> handler)
            {
                await handler.HandleAsync(message, token).ConfigureAwait(false);
                return;
            }

            await using var scope = serviceProvider.CreateAsyncScope();
            var scopedHandler = (IMessageHandlerAsync<TMessage>)scope.ServiceProvider.GetRequiredService(consumerType);
            await scopedHandler.HandleAsync(message, token).ConfigureAwait(false);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.WhenAll(_subscriptions.Select(async subscription =>
        {
            if (subscription.Channel is not null)
                return;

            await InitChannelAsync(subscription).ConfigureAwait(false);
            await InitSubscriptionAsync(subscription).ConfigureAwait(false);
        }));
    }

    public Task StopAsync(CancellationToken cancellationToken = default) =>
        Task.WhenAll(_subscriptions.Select(StopChannelAsync)).WaitAsync(cancellationToken);

    protected virtual async Task StopChannelAsync(HandlerSubscription<KafkaSubscriptionChannel> handlerSubscription)
    {
        if (handlerSubscription.Channel is null)
            return;

        await handlerSubscription.Channel.StopAsync();
        handlerSubscription.Channel = null;
    }

    protected virtual Task InitChannelAsync(HandlerSubscription<KafkaSubscriptionChannel> handlerSubscription)
    {
        var groupId = GetGroupId(handlerSubscription);
        var topicName = configuration.GetTopicName(handlerSubscription.EventType);

        var consumerConfig = new ConsumerConfig
        {
            BootstrapServers = configuration.BootstrapServers,
            GroupId = groupId,
            ClientId = $"{configuration.ClientId}.{handlerSubscription.EventTypeName}",
            AutoOffsetReset = configuration.AutoOffsetReset,
            EnableAutoCommit = false,
            AllowAutoCreateTopics = true
        };

        configuration.ApplyBrokerAuthentication(consumerConfig);

        var consumer = new ConsumerBuilder<string, byte[]>(consumerConfig).Build();
        consumer.Subscribe(topicName);

        _logger.LogInformation(
            "Initialized Kafka handler subscription for topic '{TopicName}' with group '{GroupId}'",
            topicName,
            groupId);

        handlerSubscription.Channel = new KafkaSubscriptionChannel(consumer);
        return Task.CompletedTask;
    }

    protected virtual Task InitSubscriptionAsync(HandlerSubscription<KafkaSubscriptionChannel> handlerSubscription)
    {
        var channel = handlerSubscription.Channel
            ?? throw new InvalidOperationException("Kafka channel has not been initialized.");

        if (channel.ConsumerTask is not null)
            return Task.CompletedTask;

        channel.ConsumerTask = Task.Run(async () =>
        {
            try
            {
                await KafkaConsumerLoop.RunAsync(channel.Consumer, ProcessMessageAsync, configuration, _logger, channel.StoppingTokenSource.Token)
                    .ConfigureAwait(false);
            }
            finally
            {
                channel.CloseConsumer();
            }
        });

        return Task.CompletedTask;

        async Task ProcessMessageAsync(ConsumeResult<string, byte[]> record, CancellationToken token)
        {
            var payload = await _kafkaMessageSerializer.DeserializePayloadAsync(record.Topic, record.Message.Value, token)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException("Kafka message payload could not be deserialized.");

            await handlerSubscription.MessageAsync(payload, token).ConfigureAwait(false);
        }
    }

    // topicHandler-{Guid}
    // private string GetGroupId(HandlerSubscription<KafkaSubscriptionChannel> handlerSubscription)
    // {
    //     var groupId = $"{configuration.GroupId}.{handlerSubscription.EventTypeName}";
    //     if (groupId.EndsWith("Consumer", StringComparison.InvariantCultureIgnoreCase))
    //         groupId = groupId[..^"Consumer".Length];
    //
    //     if (!handlerSubscription.IsCommandHandler || !handlerSubscription.IsSingletonHandler)
    //         groupId = $"{groupId}.{handlerSubscription.HandlerSubscriptionId}";
    //
    //     return groupId;
    // }

    // topicHandler
    private string GetGroupId(HandlerSubscription<KafkaSubscriptionChannel> handlerSubscription)
    {
        var groupId = $"{configuration.GroupId}.{handlerSubscription.EventTypeName}";

        if (groupId.EndsWith("Consumer", StringComparison.InvariantCultureIgnoreCase))
            groupId = groupId[..^"Consumer".Length];

        if (handlerSubscription.Configuration?.InstanceId is { Length: > 0 } instanceId)
            groupId = $"{groupId}.{instanceId}";

        return groupId;
    }
}

public sealed class KafkaSubscriptionChannel(KafkaConsumerClient consumer)
{
    private bool _closed;

    public KafkaConsumerClient Consumer { get; } = consumer;
    public CancellationTokenSource StoppingTokenSource { get; } = new();
    public Task? ConsumerTask { get; set; }

    public async Task StopAsync()
    {
        try
        {
            await Task.WhenAll(StoppingTokenSource.CancelAsync(), ConsumerTask ?? Task.CompletedTask);
        }
        catch (OperationCanceledException) when (StoppingTokenSource.IsCancellationRequested)
        {
        }
        finally
        {
            StoppingTokenSource.Dispose();
            CloseConsumer();
        }
    }

    internal void CloseConsumer()
    {
        if (_closed)
            return;

        _closed = true;
        try
        {
            Consumer.Close();
        }
        finally
        {
            Consumer.Dispose();
        }
    }
}
