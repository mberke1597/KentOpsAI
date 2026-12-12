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

        var teams = await _factory.WithDbAsync(db => db.Teams.OrderBy(t => t.Id).Select(t => t.Id).ToListAsync());
        Assert.Equal(new[] { "odeme", "otopark", "su", "ulasim", "vatandas" }, teams);

        var api = await _factory.WithDbAsync(db => db.Services.SingleAsync(s => s.Id == "odeme-api"));
        Assert.Equal("odeme", api.TeamId);
        Assert.Equal(ServiceType.Api, api.ServiceType);
        Assert.Equal(new[] { "odeme-db" }, api.DependsOn);
        Assert.False(api.Synthetic);
        Assert.Equal("demo-city", api.Namespace);

        var synthetic = await _factory.WithDbAsync(db => db.Services.SingleAsync(s => s.Id == "ispark-park-service"));
        Assert.True(synthetic.Synthetic);
        Assert.Equal("ispark", synthetic.Namespace);
    }

    [Fact]
    public void Parse_ReadsTheRepositoryTopology()
    {
        var document = TopologySeeder.Parse(File.ReadAllText(ContractFiles.Path("contracts", "topology.yaml")));

        Assert.Equal(1, document.Version);
        Assert.Equal(5, document.Teams.Count);
        Assert.Contains(document.Services, s => s.Name == "odeme-web" && s.ServiceType == "web");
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
