using System.Text.Json;
using Kentops.Bff.Domain.Model;
using Microsoft.Extensions.Options;

namespace Kentops.Bff.Services.Ops;

public sealed record MapGeometryDto(string Type, double[] Coordinates);

public sealed record MapPropertiesDto(
    string ServiceId,
    string Kind,
    string Name,
    string Status,
    IReadOnlyList<Guid> IncidentIds,
    string? Detail);

public sealed record MapFeatureDto(string Type, string Id, MapGeometryDto Geometry, MapPropertiesDto Properties);

public sealed record MapFeatureCollectionDto(string Type, IReadOnlyList<MapFeatureDto> Features);

/// <summary>`Map` section: where the bundled GeoJSON files live (the web's web/src/data/geo, copied into the image).</summary>
public sealed class MapOptions
{
    public const string SectionName = "Map";

    public string GeoPath { get; set; } = "/app/geo";
}

/// <summary>A location of the city map before status is joined. <paramref name="AlsoServiceId"/>: a second service the location
/// depends on, judged only by its open incidents (metro stations: the turnstiles validate İstanbulkart QR codes).</summary>
public sealed record GeoPoint(string Kind, string ServiceId, double Share, string Key, string Name, double Lng, double Lat, string Detail, string? AlsoServiceId = null);

/// <summary>
/// Real coordinates (İBB open data, see web/src/data/geo/README.md): İSPARK car parks, Metro İstanbul stations and signalised
/// junctions. Loaded once. A missing file yields no features of that kind (the map then shows what exists).
/// </summary>
public sealed class GeoCatalog(IOptions<MapOptions> options)
{
    private readonly Lazy<IReadOnlyList<GeoPoint>> _points = new(() => Load(options.Value.GeoPath));

    public IReadOnlyList<GeoPoint> Points => _points.Value;

    private static IReadOnlyList<GeoPoint> Load(string dir)
    {
        var result = new List<GeoPoint>();
        // The affected share is a demo approximation: when the owning service is not ok, only this share of its locations
        // is marked (a payment incident hits some car parks' terminals, not all).
        Read(result, dir, "ispark-parks.json", "park", "ispark-payment-service", 0.45,
            p => $"{Str(p, "district")}, {Str(p, "capacity")} araçlık {Str(p, "type").ToLowerInvariant()}");
        Read(result, dir, "metro-stations.json", "station", "metro-timetable-service", 1, p => $"{Str(p, "line")} hattı istasyonu", TurnstileService);
        Read(result, dir, "traffic-junctions.json", "junction", "tkm-probe-ingest", 0.25, _ => "Sinyalize kavşak");
        return result;
    }

    /// <summary>The QR service behind the metro turnstiles.</summary>
    public const string TurnstileService = "istanbulkart-qr-service";

    private static void Read(List<GeoPoint> into, string dir, string file, string kind, string serviceId, double share, Func<JsonElement, string> detail, string? alsoServiceId = null)
    {
        var path = Path.Combine(dir, file);
        if (!File.Exists(path))
        {
            return;
        }

        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        foreach (var feature in doc.RootElement.GetProperty("features").EnumerateArray())
        {
            var p = feature.GetProperty("properties");
            var c = feature.GetProperty("geometry").GetProperty("coordinates");
            var id = Str(p, "id");
            into.Add(new GeoPoint(kind, serviceId, share, id, Str(p, "name"), c[0].GetDouble(), c[1].GetDouble(), detail(p), alsoServiceId));
        }
    }

    private static string Str(JsonElement p, string name) =>
        p.TryGetProperty(name, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : v.ToString()) : string.Empty;
}

/// <summary>GET /bff/map/features: the locations with the status of the service that owns them, and the open incidents of that service.</summary>
public sealed class MapFeaturesService(
    OpsCatalogReader catalogReader,
    ServiceMetricsReader metricsReader,
    GeoCatalog geo,
    TimeProvider clock)
{
    public async Task<MapFeatureCollectionDto> GetAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var catalog = await catalogReader.LoadAsync(now, cancellationToken);
        var metrics = await metricsReader.LoadAsync(now, cancellationToken);
        var status = OpsReadService.ComputeAll(catalog, metrics, now).ToDictionary(c => c.Service.Id, c => c.Status, StringComparer.Ordinal);
        var openIncidents = catalog.OpenIncidents.ToList();

        var features = geo.Points.Select(point =>
        {
            var serviceStatus = status.GetValueOrDefault(point.ServiceId, ServiceHealth.Ok);
            var affected = serviceStatus != ServiceHealth.Ok && Bucket(point.Key) < point.Share * 100;
            var own = affected ? serviceStatus : ServiceHealth.Ok;
            var incidentIds = affected
                ? openIncidents.Where(i => OpsCatalog.Touches(i, point.ServiceId)).Select(i => i.Id).ToList()
                : [];
            var serviceId = point.ServiceId;
            var detail = point.Detail;
            if (point.AlsoServiceId is { } also)
            {
                // Incidents only (no 5-minute error window): the location turns red when the incident opens and green when it resolves.
                var alsoOpen = openIncidents.Where(i => OpsCatalog.Touches(i, also)).ToList();
                var alsoStatus = ServiceHealth.Fold(alsoOpen.Select(i => i.Severity), null, null, null);
                if (Rank(alsoStatus) > Rank(own))
                {
                    own = alsoStatus;
                    serviceId = also;
                    incidentIds = alsoOpen.Select(i => i.Id).ToList();
                    detail = $"{point.Detail} · turnikelerde QR doğrulaması çalışmıyor";
                }
            }

            return new MapFeatureDto(
                "Feature",
                $"{point.Kind}-{point.Key}",
                new MapGeometryDto("Point", [point.Lng, point.Lat]),
                new MapPropertiesDto(serviceId, point.Kind, point.Name, own, incidentIds, detail));
        }).ToList();

        return new MapFeatureCollectionDto("FeatureCollection", features);
    }

    private static int Rank(string status) => status == ServiceHealth.Bad ? 2 : status == ServiceHealth.Warn ? 1 : 0;

    /// <summary>Stable 0..99 bucket of a location id: the same locations stay affected between calls.</summary>
    private static int Bucket(string key) => int.TryParse(key, out var n) ? Math.Abs(n * 37) % 100 : key.Sum(ch => ch) % 100;
}
