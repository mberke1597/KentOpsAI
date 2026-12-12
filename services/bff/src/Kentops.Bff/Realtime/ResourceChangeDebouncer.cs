using System.Text.Json;
using Kentops.Bff.Infrastructure.Messaging;

namespace Kentops.Bff.Realtime;

/// <summary>
/// Payload of resourceChanged (contracts/schemas/ops-event.v1.json): a cache-invalidation hint, refetch the REST resource.
/// </summary>
public sealed record OpsEventV1(string Resource, string? Reason, DateTimeOffset UpdatedAt);

/// <summary>Builds the resourceChanged envelope (kentops.ops-event.v1, type resource.changed) as a JSON element.</summary>
public static class OpsEventEnvelope
{
    public const string Schema = "kentops.ops-event.v1";
    public const string Type = "resource.changed";

    public static JsonElement Create(string resource, string? reason, DateTimeOffset now)
    {
        var (_, json) = StreamEnvelopeSerializer.Serialize(Schema, Type, new OpsEventV1(resource, reason, now), now);
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}

/// <summary>
/// At most one emission per resource per window (5 s by default). A change that arrives inside the window is held and
/// emitted by <see cref="Flush"/> once the window has passed, so the last state is never lost. Time comes from the
/// injected clock, so tests are deterministic. Thread-safe.
/// </summary>
public sealed class ResourceChangeDebouncer(TimeProvider clock, TimeSpan? window = null)
{
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromSeconds(5);

    private readonly TimeSpan _window = window ?? DefaultWindow;
    private readonly Dictionary<string, DateTimeOffset> _lastEmitted = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <summary>Records changes and returns the resources to emit now.</summary>
    public IReadOnlyList<string> Notify(IEnumerable<string> resources)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            var emit = new List<string>();
            foreach (var resource in resources.Distinct(StringComparer.Ordinal))
            {
                if (_lastEmitted.TryGetValue(resource, out var last) && now - last < _window)
                {
                    _pending.Add(resource);
                    continue;
                }

                _lastEmitted[resource] = now;
                _pending.Remove(resource);
                emit.Add(resource);
            }
            return emit;
        }
    }

    /// <summary>Returns the held resources whose window has passed, and marks them as emitted.</summary>
    public IReadOnlyList<string> Flush()
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            var emit = new List<string>();
            foreach (var resource in _pending.ToList())
            {
                if (_lastEmitted.TryGetValue(resource, out var last) && now - last < _window)
                {
                    continue;
                }

                _lastEmitted[resource] = now;
                _pending.Remove(resource);
                emit.Add(resource);
            }
            return emit;
        }
    }
}
