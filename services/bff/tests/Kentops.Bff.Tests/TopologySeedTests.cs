using Kentops.Bff.Domain.Model;
using Kentops.Bff.Hosting;
using Kentops.Bff.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Kentops.Bff.Tests;

/// <summary>Startup seeding of teams and services from contracts/topology.yaml (Topology:Path).</summary>
public sealed class TopologySeedTests : IDisposable
{
    private readonly BffFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public async Task Startup_SeedsTeamsAndServicesFromTheTopologyFile()
    {
        using var client = _factory.CreateClient();

        // Takımlar loggen uygulama adlarıdır (loggen/common.py TEAMS ile aynı).
        var teams = await _factory.WithDbAsync(db => db.Teams.Select(t => t.Id).ToListAsync());
        foreach (var team in LoggenTeams)
        {
            Assert.Contains(team, teams);
        }

        var parkService = await _factory.WithDbAsync(db => db.Services.SingleAsync(s => s.Id == "ispark-park-service"));
        Assert.Equal("ispark", parkService.TeamId);
        Assert.Equal(ServiceType.Api, parkService.ServiceType);
        Assert.Equal(new[] { "ispark-postgres" }, parkService.DependsOn);
        Assert.True(parkService.Synthetic);
        Assert.Equal("ispark", parkService.Namespace);

        var trafficApi = await _factory.WithDbAsync(db => db.Services.SingleAsync(s => s.Id == "tkm-webapi"));
        Assert.Equal("traffic", trafficApi.TeamId);
        Assert.Equal("tkm", trafficApi.Namespace);

        var metroApi = await _factory.WithDbAsync(db => db.Services.SingleAsync(s => s.Id == "metro-mobile-api"));
        Assert.Equal("metro", metroApi.TeamId);
        Assert.Equal("metro-digital", metroApi.Namespace);

        var calculator = await _factory.WithDbAsync(db => db.Services.SingleAsync(s => s.Id == "env-aqi-calculator"));
        Assert.Equal("environment", calculator.TeamId);
        Assert.Equal(ServiceType.Worker, calculator.ServiceType);
        Assert.Equal(new[] { "env-postgres", "env-station-ingest" }, calculator.DependsOn);
        Assert.Equal("environment", calculator.Namespace);
    }

    private static readonly string[] LoggenTeams = ["ispark", "istanbulkart", "metro", "traffic", "environment"];

    [Fact]
    public void Parse_ReadsTheRepositoryTopology()
    {
        var document = TopologySeeder.Parse(File.ReadAllText(ContractFiles.Path("contracts", "topology.yaml")));

        Assert.Equal(1, document.Version);
        foreach (var team in LoggenTeams)
        {
            Assert.Contains(document.Teams, t => t.Id == team);
        }

        // Her loggen uygulamasının servisleri kendi takımına bağlı ve sentetik işaretli.
        Assert.Contains(document.Services, s => s.Name == "istanbulkart-topup-service" && s.Team == "istanbulkart" && s.Synthetic);
        Assert.Contains(document.Services, s => s.Name == "tkm-signal-gw" && s.Team == "traffic" && s.ServiceType == "gateway");
        Assert.Contains(document.Services, s => s.Name == "env-aqi-api" && s.Team == "environment" && s.ServiceType == "api");
        Assert.All(document.Services.Where(s => s.Name.StartsWith("ispark-") || s.Name.StartsWith("istanbulkart-")
                || s.Name.StartsWith("metro-") || s.Name.StartsWith("tkm-") || s.Name.StartsWith("env-")),
            s => Assert.True(s.Synthetic));
        Assert.All(document.Services, s => Assert.Contains(document.Teams, t => t.Id == s.Team));
    }

    [Fact]
    public async Task MissingTopologyFile_StartsWithoutSeedingAndServesRequests()
    {
        using var failing = new BffFactory(topologyPath: Path.Combine(Path.GetTempPath(), "kentops-missing-" + Guid.NewGuid().ToString("N") + ".yaml"));
        using var client = failing.CreateClient();

        var response = await client.GetAsync("/internal/incidents");

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, await failing.WithDbAsync(db => db.Teams.CountAsync()));
    }
}
