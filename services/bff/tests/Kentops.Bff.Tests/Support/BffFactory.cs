using System.Collections.Concurrent;
using System.Text.Json;
using Kentops.Bff.Domain.Events;
using Kentops.Bff.Infrastructure.Messaging;
using Kentops.Bff.Infrastructure.Persistence;
using Kentops.Bff.Domain.Knowledge;
using Kentops.Bff.Infrastructure.Redis;
using Kentops.Bff.Workers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kentops.Bff.Tests.Support;

/// <summary>One message that the BFF would have written to Redis (the serialized envelope, as stored in `data`).</summary>
public sealed record PublishedMessage(string Stream, string Json)
{
    public JsonElement Root => JsonDocument.Parse(Json).RootElement.Clone();
}

/// <summary>Records envelopes instead of writing to Redis. The envelope JSON is the one the outbox stored.</summary>
public sealed class FakeStreamPublisher : IStreamPublisher
{
    private readonly ConcurrentQueue<PublishedMessage> _messages = new();

    /// <summary>While true, XADD fails (simulated Redis outage).</summary>
    public bool Failing { get; set; }

    public Task AppendAsync(string stream, string envelopeJson, CancellationToken cancellationToken)
    {
        if (Failing)
        {
            throw new InvalidOperationException("simulated Redis outage");
        }
        _messages.Enqueue(new PublishedMessage(stream, envelopeJson));
        return Task.CompletedTask;
    }

    public IReadOnlyList<PublishedMessage> All => _messages.ToArray();

    public IReadOnlyList<PublishedMessage> On(string stream) => _messages.Where(m => m.Stream == stream).ToArray();
}

/// <summary>Test clock: fixed until moved. Drives outbox timestamps and the correlation window bucket of the dedupe key.</summary>
public sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now = _now.Add(by);
}

/// <summary>Sequential incident numbers, standing in for the Postgres sequence.</summary>
public sealed class FakeIncidentNumberSource : IIncidentNumberSource
{
    private int _last;

    public Task<int> NextAsync(CancellationToken cancellationToken) => Task.FromResult(Interlocked.Increment(ref _last));
}

public sealed class FakeRedisProbe : IRedisProbe
{
    public bool Available { get; set; } = true;

    public Task<bool> IsAvailableAsync(CancellationToken cancellationToken) => Task.FromResult(Available);
}

/// <summary>
/// Hosts the BFF in-process with EF Core InMemory and fake Redis-facing services. Background workers are off.
/// </summary>
public sealed class BffFactory(
    string internalToken = "",
    string? topologyPath = null,
    IReadOnlyDictionary<string, string>? extraSettings = null,
    string environment = "Development") : WebApplicationFactory<Program>
{
    private readonly string _databaseName = Guid.NewGuid().ToString("N");

    public FakeStreamPublisher Publisher { get; } = new();
    public FakeRedisProbe Redis { get; } = new();
    public ManualTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 12, 14, 33, 0, TimeSpan.Zero));
    public FakeKnowledgeStore Knowledge { get; } = new();
    public FakeEmbeddingClient Embeddings { get; } = new();

    /// <summary>Knowledge:Path for reindex tests. Defaults to the repository corpus (docs/knowledge).</summary>
    public string KnowledgePath { get; set; } = ContractFiles.Path("docs", "knowledge");
    public FakePrometheusClient Prometheus { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);
        builder.UseSetting("ConnectionStrings:Postgres", "Host=unused;Database=unused");
        builder.UseSetting("Redis:ConnectionString", "localhost:6379,abortConnect=false");
        builder.UseSetting("Internal:Token", internalToken);
        builder.UseSetting("Workers:Enabled", "false");
        builder.UseSetting("OTEL_SDK_DISABLED", "true");
        // Defaults to the repository topology so tests see the same teams and services the ConfigMap would ship.
        builder.UseSetting("Topology:Path", topologyPath ?? ContractFiles.Path("contracts", "topology.yaml"));
        builder.UseSetting("Embedding:Dim", Embeddings.Dimension.ToString(System.Globalization.CultureInfo.InvariantCulture));
        builder.UseSetting("Knowledge:Path", KnowledgePath);
        foreach (var (key, value) in extraSettings ?? new Dictionary<string, string>())
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<DbContextOptions<KentOpsDbContext>>();
            services.RemoveAll<Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptionsConfiguration<KentOpsDbContext>>();
            // EF allows one database provider per container: drop everything Npgsql registered.
            foreach (var descriptor in services.Where(d => IsNpgsql(d.ServiceType) || (d.ImplementationType is not null && IsNpgsql(d.ImplementationType))).ToList())
            {
                services.Remove(descriptor);
            }
            services.AddDbContext<KentOpsDbContext>(options => options.UseInMemoryDatabase(_databaseName));

            services.RemoveAll<IStreamPublisher>();
            services.AddSingleton<IStreamPublisher>(Publisher);

            services.RemoveAll<IIncidentNumberSource>();
            services.AddSingleton<IIncidentNumberSource>(new FakeIncidentNumberSource());

            services.RemoveAll<IRedisProbe>();
            services.AddSingleton<IRedisProbe>(Redis);

            services.AddSingleton<TimeProvider>(Clock);

            // Knowledge: the fake store answers "is this skill card version approved" from the same EF data the SQL view joins.
            Knowledge.ApprovedSkillCardVersion = (cardId, version) => WithDbAsync(db => db.SkillCardVersions
                .AnyAsync(v => v.CardId == cardId && v.Version == version && v.Status == SkillCardStatus.Approved));
            services.RemoveAll<IKnowledgeStore>();
            services.AddSingleton<IKnowledgeStore>(Knowledge);
            services.RemoveAll<IEmbeddingClient>();
            services.AddSingleton<IEmbeddingClient>(Embeddings);
            services.RemoveAll<Kentops.Bff.Services.Prometheus.IPrometheusClient>();
            services.AddSingleton<Kentops.Bff.Services.Prometheus.IPrometheusClient>(Prometheus);
        });
    }

    private static bool IsNpgsql(Type type) => type.Assembly.GetName().Name?.StartsWith("Npgsql", StringComparison.Ordinal) == true;

    /// <summary>Publishes every outbox row that is due (Workers are off in tests), then returns the recording publisher.</summary>
    public async Task<FakeStreamPublisher> DrainOutboxAsync()
    {
        await Services.GetRequiredService<OutboxPublisher>().DrainOnceAsync();
        return Publisher;
    }

    /// <summary>Runs an action against the scoped DbContext of the test host (for seeding and assertions).</summary>
    public async Task<T> WithDbAsync<T>(Func<KentOpsDbContext, Task<T>> action)
    {
        using var scope = Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<KentOpsDbContext>());
    }

    public Task WithDbAsync(Func<KentOpsDbContext, Task> action) => WithDbAsync(async db => { await action(db); return 0; });
}
