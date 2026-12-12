using Kentops.Bff.Domain.Model;
using Kentops.Bff.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Kentops.Bff.Hosting;

/// <summary>Where the topology file is read from. Shipped as a ConfigMap (contracts/topology.yaml).</summary>
public sealed class TopologyOptions
{
    public const string SectionName = "Topology";
    public const string DefaultPath = "/etc/kentops/topology.yaml";

    public string Path { get; set; } = DefaultPath;
}

/// <summary>Shape of contracts/topology.yaml (only the fields the BFF stores).</summary>
public sealed class TopologyDocument
{
    public int Version { get; set; }
    public List<TopologyTeam> Teams { get; set; } = new();
    public List<TopologyService> Services { get; set; } = new();
}

public sealed class TopologyTeam
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
}

public sealed class TopologyService
{
    public string Name { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? Namespace { get; set; }
    public string Team { get; set; } = string.Empty;
    public string ServiceType { get; set; } = string.Empty;
    public string? Language { get; set; }
    public string? Runtime { get; set; }
    public bool Synthetic { get; set; }
    public bool Placeholder { get; set; }
    public List<string>? DependsOn { get; set; }
    public List<string>? ExternalDependencies { get; set; }
    public List<string>? SharedInfra { get; set; }
}

/// <summary>
/// Upserts teams and services from the topology file at startup. A missing file is a warning, not an error: the BFF
/// keeps running with whatever is already in the database. Failures (unreadable file, database not migrated yet) are
/// logged and do not stop the host. Seeding never deletes rows: entries removed from the file stay in the database.
/// </summary>
public sealed class TopologySeeder(
    IServiceScopeFactory scopes,
    IOptions<TopologyOptions> options,
    ILogger<TopologySeeder> logger) : IHostedService
{
    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var path = options.Value.Path;
            if (!File.Exists(path))
            {
                logger.LogWarning("topology file {Path} not found; teams and services are not seeded", path);
                return;
            }

            var document = Parse(await File.ReadAllTextAsync(path, cancellationToken));
            await SeedAsync(document, cancellationToken);
            logger.LogInformation("seeded {Teams} teams and {Services} services from {Path}", document.Teams.Count, document.Services.Count, path);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "topology seed failed; the BFF starts without it");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public static TopologyDocument Parse(string yaml)
    {
        var document = Deserializer.Deserialize<TopologyDocument>(yaml)
            ?? throw new InvalidDataException("topology file is empty.");
        if (document.Version < 1)
        {
            throw new InvalidDataException("topology version must be 1 or higher.");
        }
        return document;
    }

    /// <summary>Upserts all teams first, then the services whose team is known. Services with an unknown team are skipped with a warning.</summary>
    internal async Task SeedAsync(TopologyDocument document, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<KentOpsDbContext>();

        var teams = await db.Teams.ToDictionaryAsync(t => t.Id, cancellationToken);
        foreach (var team in document.Teams)
        {
            if (teams.TryGetValue(team.Id, out var existing))
            {
                existing.DisplayName = team.DisplayName;
                continue;
            }
            var added = new Team { Id = team.Id, DisplayName = team.DisplayName };
            db.Teams.Add(added);
            teams[added.Id] = added;
        }

        var services = await db.Services.ToDictionaryAsync(s => s.Id, cancellationToken);
        foreach (var entry in document.Services)
        {
            if (!teams.ContainsKey(entry.Team))
            {
                logger.LogWarning("topology service {Service} references unknown team {Team}; skipped", entry.Name, entry.Team);
                continue;
            }
            if (!Enum.TryParse<ServiceType>(entry.ServiceType, ignoreCase: true, out var serviceType))
            {
                logger.LogWarning("topology service {Service} has unknown serviceType {ServiceType}; skipped", entry.Name, entry.ServiceType);
                continue;
            }

            if (!services.TryGetValue(entry.Name, out var service))
            {
                service = new Service { Id = entry.Name };
                db.Services.Add(service);
                services[entry.Name] = service;
            }
            service.DisplayName = entry.DisplayName;
            service.Namespace = string.IsNullOrWhiteSpace(entry.Namespace) ? "demo-city" : entry.Namespace;
            service.TeamId = entry.Team;
            service.ServiceType = serviceType;
            service.Language = entry.Language;
            service.Runtime = entry.Runtime;
            service.Synthetic = entry.Synthetic;
            service.Placeholder = entry.Placeholder;
            service.DependsOn = entry.DependsOn ?? new List<string>();
            service.ExternalDependencies = entry.ExternalDependencies ?? new List<string>();
            service.SharedInfra = entry.SharedInfra ?? new List<string>();
        }

        await db.SaveChangesAsync(cancellationToken);
    }
}
