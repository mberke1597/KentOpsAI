using Kentops.Bff.Domain.Events;
using Kentops.Bff.Domain.Json;
using StackExchange.Redis;
using System.Text.Json;

namespace Kentops.Bff.Infrastructure.Messaging;

/// <summary>Publishes envelopes to Redis Streams. Implementations must not throw for validation reasons only.</summary>
public interface IStreamPublisher
{
    /// <summary>Wraps <paramref name="payload"/> in a streams envelope and appends it to <paramref name="stream"/>. Returns the envelope id.</summary>
    Task<Guid> PublishAsync<TPayload>(string stream, string schema, string type, TPayload payload, CancellationToken cancellationToken);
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

/// <summary>XADD stream MAXLEN ~ 10000 * data &lt;envelope json&gt;.</summary>
public sealed class RedisStreamPublisher(IConnectionMultiplexer redis, TimeProvider clock) : IStreamPublisher
{
    public async Task<Guid> PublishAsync<TPayload>(string stream, string schema, string type, TPayload payload, CancellationToken cancellationToken)
    {
        var (id, json) = StreamEnvelopeSerializer.Serialize(schema, type, payload, clock.GetUtcNow());
        cancellationToken.ThrowIfCancellationRequested();
        await redis.GetDatabase().StreamAddAsync(
            stream,
            [new NameValueEntry(StreamNames.DataField, json)],
            maxLength: StreamNames.MaxLength,
            useApproximateMaxLength: true);
        return id;
    }
}
