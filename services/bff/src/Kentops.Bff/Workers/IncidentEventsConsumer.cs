using System.Text.Json;
using Kentops.Bff.Domain.Events;
using Kentops.Bff.Realtime;
using Kentops.Bff.Infrastructure.Redis;
using Microsoft.AspNetCore.SignalR;
using StackExchange.Redis;

namespace Kentops.Bff.Workers;

/// <summary>
/// Consumes incidents.events (consumer group "bff-hub") and forwards every envelope to SignalR clients as
/// "incidentEvent", then sends the v1 typed method to its groups and the debounced resourceChanged hints (see
/// <see cref="IncidentHubRouting"/>), then XACKs. Uses its own multiplexer so BLOCK reads do not stall the publisher
/// connection. Redis outages are survived with exponential backoff (1 s up to 30 s) and a reconnect.
/// </summary>
public sealed class IncidentEventsConsumer(
    IHubContext<OpsHub> hub,
    IConfiguration configuration,
    ILogger<IncidentEventsConsumer> logger,
    TimeProvider clock) : BackgroundService
{
    public const string GroupName = "bff-hub";
    private const int BatchSize = 50;
    private const int BlockMilliseconds = 2000;
    private static readonly TimeSpan MinBackoff = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    private readonly string _consumerName = Environment.MachineName;
    private readonly ResourceChangeDebouncer _resourceDebouncer = new(clock);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var connectionString = configuration[RedisRegistration.ConnectionStringKey]
            ?? throw new InvalidOperationException("Redis:ConnectionString is not configured.");
        var backoff = MinBackoff;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var multiplexer = await ConnectionMultiplexer.ConnectAsync(RedisRegistration.CreateOptions(connectionString));
                var db = multiplexer.GetDatabase();
                await EnsureGroupAsync(db);
                logger.LogInformation("incidents.events consumer {Consumer} attached to group {Group}", _consumerName, GroupName);

                backoff = MinBackoff;
                await ReprocessPendingAsync(db, stoppingToken);

                while (!stoppingToken.IsCancellationRequested)
                {
                    var result = await db.ExecuteAsync(
                        "XREADGROUP", "GROUP", GroupName, _consumerName,
                        "COUNT", BatchSize, "BLOCK", BlockMilliseconds,
                        "STREAMS", StreamNames.IncidentsEvents, ">");

                    foreach (var entry in ParseEntries(result))
                    {
                        await ForwardAsync(db, entry.Id, entry.Data, stoppingToken);
                    }

                    // Held resourceChanged hints are sent once their window has passed, even when no new event arrives.
                    await EmitResourceChangesAsync(_resourceDebouncer.Flush(), null, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "incidents.events consumer failed; retrying in {Backoff}", backoff);
                await Task.Delay(backoff, stoppingToken).ConfigureAwait(false);
                backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
            }
        }
    }

    /// <summary>XGROUP CREATE ... $ MKSTREAM, ignoring BUSYGROUP (the group already exists).</summary>
    private static async Task EnsureGroupAsync(IDatabase db)
    {
        try
        {
            await db.StreamCreateConsumerGroupAsync(StreamNames.IncidentsEvents, GroupName, "$", createStream: true);
        }
        catch (RedisServerException ex) when (ex.Message.Contains("BUSYGROUP", StringComparison.Ordinal))
        {
            // already exists: a restarted consumer continues from the group position
        }
    }

    /// <summary>Re-delivers this consumer's pending entries (read from ID 0) after a reconnect, so a failed forward is retried.</summary>
    private async Task ReprocessPendingAsync(IDatabase db, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var result = await db.ExecuteAsync(
                "XREADGROUP", "GROUP", GroupName, _consumerName,
                "COUNT", BatchSize, "STREAMS", StreamNames.IncidentsEvents, "0");
            var entries = ParseEntries(result).ToList();
            if (entries.Count == 0)
            {
                return;
            }
            foreach (var entry in entries)
            {
                await ForwardAsync(db, entry.Id, entry.Data, cancellationToken);
            }
        }
    }

    private async Task ForwardAsync(IDatabase db, string id, string? data, CancellationToken cancellationToken)
    {
        if (data is null)
        {
            logger.LogWarning("incidents.events message {MessageId} has no data field; acknowledged and skipped", id);
            await db.StreamAcknowledgeAsync(StreamNames.IncidentsEvents, GroupName, id);
            return;
        }

        JsonElement envelope;
        try
        {
            using var document = JsonDocument.Parse(data);
            envelope = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "incidents.events message {MessageId} is not valid JSON; acknowledged and skipped", id);
            await db.StreamAcknowledgeAsync(StreamNames.IncidentsEvents, GroupName, id);
            return;
        }

        await hub.Clients.All.SendAsync(OpsHub.IncidentEventMethod, envelope, cancellationToken);

        var plan = IncidentHubRouting.Plan(envelope);
        if (plan.TypedMethod is not null && plan.Groups.Count > 0)
        {
            await hub.Clients.Groups(plan.Groups).SendAsync(plan.TypedMethod, envelope, cancellationToken);
        }
        await EmitResourceChangesAsync(_resourceDebouncer.Notify(plan.Resources), plan.EventType, cancellationToken);

        await db.StreamAcknowledgeAsync(StreamNames.IncidentsEvents, GroupName, id);
    }

    private async Task EmitResourceChangesAsync(IReadOnlyList<string> resources, string? reason, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        foreach (var resource in resources)
        {
            await hub.Clients.All.SendAsync(OpsHub.ResourceChangedMethod, OpsEventEnvelope.Create(resource, reason, now), cancellationToken);
        }
    }

    /// <summary>Parses XREADGROUP replies: [[stream, [[id, [field, value, ...]], ...]], ...] or nil on timeout.</summary>
    internal static IEnumerable<(string Id, string? Data)> ParseEntries(RedisResult result)
    {
        if (result.IsNull)
        {
            yield break;
        }

        foreach (var streamReply in (RedisResult[])result!)
        {
            var parts = (RedisResult[])streamReply!;
            foreach (var entry in (RedisResult[])parts[1]!)
            {
                var pair = (RedisResult[])entry!;
                var fields = (RedisResult[])pair[1]!;
                string? data = null;
                for (var i = 0; i + 1 < fields.Length; i += 2)
                {
                    if (fields[i].ToString() == StreamNames.DataField)
                    {
                        data = fields[i + 1].ToString();
                    }
                }
                yield return (pair[0].ToString(), data);
            }
        }
    }
}
