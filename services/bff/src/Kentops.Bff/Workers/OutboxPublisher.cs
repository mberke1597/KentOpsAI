using Kentops.Bff.Domain.Model;
using Kentops.Bff.Infrastructure.Messaging;
using Kentops.Bff.Infrastructure.Persistence;
using Kentops.Bff.Observability;
using Microsoft.EntityFrameworkCore;

namespace Kentops.Bff.Workers;

/// <summary>
/// Drains outbox_messages to Redis Streams in Seq order. Every poll (500 ms) takes a batch of unpublished rows, XADDs
/// each one (same envelope id as the row), and sets published_at. A failed XADD increments attempts, stops the batch so
/// later rows do not overtake it, and is retried on the next poll.
/// Two replicas: on Postgres the batch is selected with FOR UPDATE SKIP LOCKED inside one transaction, so each row is
/// claimed by one replica at a time. Delivery is at-least-once (a crash after XADD and before commit re-sends the row
/// with the same envelope id).
/// </summary>
public sealed class OutboxPublisher(IServiceScopeFactory scopes, ILogger<OutboxPublisher> logger, TimeProvider clock) : BackgroundService
{
    public const int BatchSize = 50;
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PollInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await DrainOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "outbox drain failed; retrying on the next poll");
            }

            try
            {
                await timer.WaitForNextTickAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Publishes every row that can be published right now (batch after batch, stopping at the first failure) and
    /// updates the kentops_bff_outbox_pending gauge. Returns the number of rows published. Tests call it for a
    /// deterministic drain; the hosted service calls it on each poll.
    /// </summary>
    public async Task<int> DrainOnceAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<KentOpsDbContext>();
        var publisher = scope.ServiceProvider.GetRequiredService<IStreamPublisher>();

        var total = 0;
        while (true)
        {
            var batch = await DrainBatchAsync(db, publisher, cancellationToken);
            total += batch.Published;
            if (batch.Failed || batch.Fetched < BatchSize)
            {
                break;
            }
        }

        OutboxMetrics.Pending.Set(await db.Outbox.CountAsync(m => m.PublishedAt == null, cancellationToken));
        return total;
    }

    private async Task<(int Fetched, int Published, bool Failed)> DrainBatchAsync(
        KentOpsDbContext db,
        IStreamPublisher publisher,
        CancellationToken cancellationToken)
    {
        // Relational providers: one transaction around select + XADD + update, so the row locks taken by SKIP LOCKED
        // are held until published_at is committed. InMemory has no transactions and no row locks.
        var isRelational = db.Database.IsRelational();
        await using var transaction = isRelational ? await db.Database.BeginTransactionAsync(cancellationToken) : null;

        var rows = await SelectBatchAsync(db, isRelational, cancellationToken);
        var published = 0;
        var failed = false;
        var now = clock.GetUtcNow();

        foreach (var row in rows)
        {
            try
            {
                await publisher.AppendAsync(row.Stream, row.Payload, cancellationToken);
                row.PublishedAt = now;
                published++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                row.Attempts++;
                failed = true;
                logger.LogWarning(ex, "XADD of outbox message {MessageId} to {Stream} failed (attempt {Attempts})", row.Id, row.Stream, row.Attempts);
                break;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        return (rows.Count, published, failed);
    }

    private static async Task<List<OutboxMessage>> SelectBatchAsync(KentOpsDbContext db, bool isRelational, CancellationToken cancellationToken)
    {
        // Npgsql: row locks so that two replicas never take the same rows. The SQL is Postgres-only, hence the guard.
        if (isRelational && db.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) == true)
        {
            return await db.Outbox
                .FromSql($"SELECT * FROM outbox_messages WHERE published_at IS NULL ORDER BY seq LIMIT {BatchSize} FOR UPDATE SKIP LOCKED")
                .ToListAsync(cancellationToken);
        }

        return await db.Outbox
            .Where(m => m.PublishedAt == null)
            .OrderBy(m => m.Seq)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);
    }
}
