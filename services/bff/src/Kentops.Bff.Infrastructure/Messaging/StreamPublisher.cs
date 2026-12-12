using Kentops.Bff.Domain.Events;
using Kentops.Bff.Domain.Json;
using Kentops.Bff.Domain.Model;
using StackExchange.Redis;
using System.Text.Json;

namespace Kentops.Bff.Infrastructure.Messaging;

/// <summary>
/// Appends already-serialized envelopes to Redis Streams. Only the outbox publisher calls it; domain code never writes
/// to Redis directly (it enqueues an <see cref="OutboxMessage"/> in the same transaction as the change).
/// Delivery is at-least-once: the envelope id is stable, so consumers may dedupe on it.
/// </summary>
public interface IStreamPublisher
{
    /// <summary>XADD <paramref name="stream"/> with <paramref name="envelopeJson"/> as the single `data` field.</summary>
    Task AppendAsync(string stream, string envelopeJson, CancellationToken cancellationToken);
}

/// <summary>Builds the envelope JSON exactly as it is written to the stream field `data`.</summary>
public static class StreamEnvelopeSerializer
{
    public static (Guid Id, string Json) Serialize<TPayload>(string schema, string type, TPayload payload, DateTimeOffset ts)
    {
        var id = Guid.NewGuid();
        var envelope = new StreamEnvelope<TPayload>(schema, id, ts, type, payload);
        return (id, JsonSerializer.Serialize(envelope, KentOpsJson.Events));
    }
}

/// <summary>Creates outbox rows. The envelope (id and ts) is fixed here, so the later XADD writes the same id.</summary>
public static class OutboxMessageFactory
{
    public static OutboxMessage Create<TPayload>(string stream, string schema, string type, TPayload payload, DateTimeOffset now)
    {
        var (id, json) = StreamEnvelopeSerializer.Serialize(schema, type, payload, now);
        return new OutboxMessage
        {
            Id = id,
            Stream = stream,
            Schema = schema,
            Type = type,
            Payload = json,
            CreatedAt = now,
            PublishedAt = null,
            Attempts = 0,
        };
    }
}

/// <summary>XADD stream MAXLEN ~ 10000 * data &lt;envelope json&gt;.</summary>
public sealed class RedisStreamPublisher(IConnectionMultiplexer redis) : IStreamPublisher
{
    public async Task AppendAsync(string stream, string envelopeJson, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await redis.GetDatabase().StreamAddAsync(
            stream,
            [new NameValueEntry(StreamNames.DataField, envelopeJson)],
            maxLength: StreamNames.MaxLength,
            useApproximateMaxLength: true);
    }
}
