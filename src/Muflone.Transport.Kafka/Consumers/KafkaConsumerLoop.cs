using System.Globalization;
using System.Text;
using Confluent.Kafka;
using Microsoft.Extensions.Logging;
using Muflone.Transport.Kafka.Models;

namespace Muflone.Transport.Kafka.Consumers;

internal static class KafkaConsumerLoop
{
    private const int MaxAttempts = 3;

    internal static async Task RunAsync(
        IConsumer<string, byte[]> consumer,
        Func<ConsumeResult<string, byte[]>, CancellationToken, Task> processMessage,
        KafkaConfiguration configuration,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        IProducer<string, byte[]>? deadLetterProducer = null;
        var deadLetterTopic = configuration.DeadLetterTopic;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                ConsumeResult<string, byte[]>? record;
                try
                {
                    record = consumer.Consume(cancellationToken);
                }
                catch (ConsumeException ex)
                {
                    logger.LogError(ex, "Kafka consume error: {ErrorReason}", ex.Error.Reason);
                    continue;
                }

                if (record?.Message?.Value is null)
                    continue;

                var processingError = await ProcessWithRetriesAsync(record, processMessage, logger, cancellationToken)
                    .ConfigureAwait(false);
                if (processingError is not null)
                {
                    if (string.IsNullOrWhiteSpace(deadLetterTopic) || string.Equals(deadLetterTopic, record.Topic, StringComparison.Ordinal))
                    {
                        logger.LogError(processingError, "Stopping Kafka consumer after {Attempts} failed attempts for {TopicPartitionOffset}. A separate dead-letter topic must be configured to continue", MaxAttempts, record.TopicPartitionOffset);
                        return;
                    }

                    try
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        deadLetterProducer ??= CreateDeadLetterProducer(configuration);
                        var delivery = await deadLetterProducer.ProduceAsync(deadLetterTopic,
                            CreateDeadLetterMessage(record, processingError), cancellationToken).ConfigureAwait(false);

                        if (delivery.Status != PersistenceStatus.Persisted)
                            throw new InvalidOperationException($"Kafka reported dead-letter delivery as {delivery.Status}.");

                        logger.LogWarning(processingError, "Sent Kafka record at {TopicPartitionOffset} to dead-letter topic '{DeadLetterTopic}' after {Attempts} failed attempts", record.TopicPartitionOffset, deadLetterTopic, MaxAttempts);
                    }
                    catch (Exception ex)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        logger.LogError(ex, "Stopping Kafka consumer after dead-letter publish failed for {TopicPartitionOffset} to '{DeadLetterTopic}'", record.TopicPartitionOffset, deadLetterTopic);
                        return;
                    }
                }

                try
                {
                    consumer.Commit(record);
                }
                catch (KafkaException ex)
                {
                    logger.LogError(ex, "Stopping Kafka consumer after offset commit failed for {TopicPartitionOffset}", record.TopicPartitionOffset);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            deadLetterProducer?.Dispose();
        }
    }

    private static async Task<Exception?> ProcessWithRetriesAsync(
        ConsumeResult<string, byte[]> record,
        Func<ConsumeResult<string, byte[]>, CancellationToken, Task> processMessage,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                await processMessage(record, cancellationToken).ConfigureAwait(false);
                return null;
            }
            catch (Exception ex)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (attempt == MaxAttempts)
                    return ex;

                logger.LogWarning(ex, "Retrying Kafka message at {TopicPartitionOffset} after attempt {Attempt} failed", record.TopicPartitionOffset, attempt);
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static IProducer<string, byte[]> CreateDeadLetterProducer(KafkaConfiguration configuration)
    {
        var producerConfig = new ProducerConfig
        {
            BootstrapServers = configuration.BootstrapServers,
            ClientId = $"{configuration.ClientId}.dlq",
            AllowAutoCreateTopics = false,
            Acks = Acks.All,
            EnableIdempotence = true,
            MessageTimeoutMs = 5000
        };
        configuration.ApplyBrokerAuthentication(producerConfig);
        return new ProducerBuilder<string, byte[]>(producerConfig).Build();
    }

    private static Message<string, byte[]> CreateDeadLetterMessage(ConsumeResult<string, byte[]> record, Exception error)
    {
        var headers = new Headers();
        if (record.Message.Headers is not null)
        {
            foreach (var header in record.Message.Headers)
                headers.Add(header.Key, header.GetValueBytes());
        }

        headers.Add("muflone-dlq-source-topic", Encoding.UTF8.GetBytes(record.Topic));
        headers.Add("muflone-dlq-source-partition", Encoding.UTF8.GetBytes(record.Partition.Value.ToString(CultureInfo.InvariantCulture)));
        headers.Add("muflone-dlq-source-offset", Encoding.UTF8.GetBytes(record.Offset.Value.ToString(CultureInfo.InvariantCulture)));
        headers.Add("muflone-dlq-error-type", Encoding.UTF8.GetBytes(error.GetType().FullName ?? error.GetType().Name));

        return new Message<string, byte[]>
        {
            Key = record.Message.Key,
            Value = record.Message.Value,
            Headers = headers
        };
    }
}
