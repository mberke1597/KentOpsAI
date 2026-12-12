using System.Net;
using Kentops.Bff.Tests.Support;
using Xunit;

namespace Kentops.Bff.Tests;

/// <summary>GET /bff/map/features: real coordinates joined with the status of the owning service.</summary>
public sealed class MapFeaturesTests : IDisposable
{
    private readonly BffFactory _factory = new(extraSettings: new Dictionary<string, string>
    {
        ["Map:GeoPath"] = ContractFiles.Path("web", "src", "data", "geo"),
    });
    private readonly HttpClient _client;

    public MapFeaturesTests() => _client = _factory.CreateClient();

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [Fact]
    public async Task ReturnsGeoJsonOfParksStationsAndJunctions_AllOkWithoutIncidents()
    {
        var body = await (await _client.GetAsync("/bff/map/features")).JsonAsync();

        Assert.Equal("FeatureCollection", body.GetProperty("type").GetString());
        var features = body.GetProperty("features").EnumerateArray().ToList();
        Assert.Contains(features, f => f.GetProperty("properties").GetProperty("kind").GetString() == "park");
        Assert.Contains(features, f => f.GetProperty("properties").GetProperty("kind").GetString() == "station");
        Assert.Contains(features, f => f.GetProperty("properties").GetProperty("kind").GetString() == "junction");
        var first = features[0];
        Assert.Equal("Point", first.GetProperty("geometry").GetProperty("type").GetString());
        Assert.Equal(2, first.GetProperty("geometry").GetProperty("coordinates").GetArrayLength());
        Assert.All(features, f => Assert.Equal("ok", f.GetProperty("properties").GetProperty("status").GetString()));
    }

    [Fact]
    public async Task OpenIncident_MarksAShareOfTheOwningServicesLocations()
    {
        var created = await _client.PostAsync("/internal/incidents", HttpHelpers.Body(new
        {
            title = "İSPARK ödeme terminalleri",
            team = "ispark",
            services = new[] { "ispark-payment-service" },
            alertIds = Array.Empty<Guid>(),
            correlation = new { rule = "rule-map", windowSec = 0 },
        }));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var body = await (await _client.GetAsync("/bff/map/features")).JsonAsync();
        var parks = body.GetProperty("features").EnumerateArray()
            .Where(f => f.GetProperty("properties").GetProperty("kind").GetString() == "park").ToList();

        var affected = parks.Where(f => f.GetProperty("properties").GetProperty("status").GetString() != "ok").ToList();
        Assert.NotEmpty(affected);
        Assert.True(affected.Count < parks.Count);
        Assert.All(affected, f => Assert.Single(f.GetProperty("properties").GetProperty("incidentIds").EnumerateArray()));
    }
}
