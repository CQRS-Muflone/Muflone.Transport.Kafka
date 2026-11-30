using Confluent.Kafka;
using Confluent.SchemaRegistry;
using Muflone.Transport.Kafka.Models;

namespace Muflone.Transport.Kafka.Tests;

public sealed class KafkaIntegrationTheoryAttribute : TheoryAttribute
{
    public KafkaIntegrationTheoryAttribute() => Skip = KafkaIntegration.SkipReason;
}

public sealed class KafkaIntegrationFactAttribute : FactAttribute
    {
    public KafkaIntegrationFactAttribute() => Skip = KafkaIntegration.SkipReason;
}

public sealed class KafkaSaslFactAttribute : FactAttribute
{
    public KafkaSaslFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("MUFLONE_KAFKA_SASL_TESTS") != "1")
            Skip = "Start the SASL Kafka broker with Docker Compose and set MUFLONE_KAFKA_SASL_TESTS=1.";
    }
}

internal static class KafkaIntegration
{
    internal static string? SkipReason => Environment.GetEnvironmentVariable("MUFLONE_KAFKA_INTEGRATION_TESTS") == "1"
        ? null
        : "Start Kafka and Schema Registry with Docker Compose and set MUFLONE_KAFKA_INTEGRATION_TESTS=1.";

    internal static KafkaConfiguration CreateConfiguration(KafkaSerializationFormat format)
    {
        var testId = $"integration-{Guid.NewGuid():N}";
        return new KafkaConfiguration("localhost:9092", testId)
        {
            SerializationFormat = format,
            SchemaRegistryUrl = format == KafkaSerializationFormat.Legacy ? null : "http://localhost:8081",
            SchemaRegistryAutoRegisterSchemas = true,
            TopicNamingConvention = type => $"{testId}.{type.Name.ToLowerInvariant()}"
        };
    }

    internal static KafkaConfiguration CreateSaslConfiguration()
    {
        var configuration = CreateConfiguration(KafkaSerializationFormat.Legacy);
        configuration.BrokerSecurityProtocol = SecurityProtocol.SaslPlaintext;
        configuration.BrokerSaslMechanism = SaslMechanism.Plain;
        configuration.BrokerUsername = "admin";
        configuration.BrokerPassword = "admin-secret";
        return configuration;
    }

    internal static async Task AssertRegisteredSchemaAsync<TMessage>(KafkaConfiguration configuration)
    {
        if (configuration.SerializationFormat == KafkaSerializationFormat.Legacy)
            return;

        using var registry = new CachedSchemaRegistryClient(new SchemaRegistryConfig
        {
            Url = configuration.SchemaRegistryUrl!,
            RequestTimeoutMs = 5000
        });

        var subject = $"{configuration.GetTopicName(typeof(TMessage))}-value";
        var schema = await registry.GetLatestSchemaAsync(subject);
        var expectedSchemaType = configuration.SerializationFormat switch
        {
            KafkaSerializationFormat.Json => SchemaType.Json,
            KafkaSerializationFormat.Avro => SchemaType.Avro,
            KafkaSerializationFormat.Protobuf => SchemaType.Protobuf,
            _ => throw new ArgumentOutOfRangeException(nameof(configuration))
        };

        Assert.Equal(expectedSchemaType, schema.SchemaType);
    }
}
