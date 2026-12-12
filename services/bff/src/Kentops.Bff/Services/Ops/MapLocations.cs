using System.Text.Json;

namespace Kentops.Bff.Services.Ops;

/// <summary>A fixed city location shown on the map, owned by one service.</summary>
public sealed record MapLocation(
    string Id, string Kind, string ServiceId, string Name, string Detail, double Longitude, double Latitude);

/// <summary>
/// The real İBB open data coordinates of web/src/data/geo, embedded into the assembly so the UI mock and the BFF share
/// one source. Read once.
/// </summary>
public static class MapLocations
{
    private static readonly Lazy<IReadOnlyList<MapLocation>> Loaded = new(() =>
    [
        .. Read("ispark-parks", "park", "ispark-payment-service",
            p => $"{Text(p, "district")}, {Text(p, "capacity")} araçlık {Text(p, "type").ToLowerInvariant()}"),
        .. Read("metro-stations", "station", "metro-timetable-service", p => $"{Text(p, "line")} hattı istasyonu"),
        .. Read("traffic-junctions", "junction", "tkm-probe-ingest", _ => "Sinyalize kavşak"),
    ]);

    public static IReadOnlyList<MapLocation> All => Loaded.Value;

    private static string Text(JsonElement properties, string name) => properties.GetProperty(name).ToString();

    private static List<MapLocation> Read(string file, string kind, string serviceId, Func<JsonElement, string> detail)
    {
        using var stream = typeof(MapLocations).Assembly.GetManifestResourceStream($"geo/{file}.json")
            ?? throw new InvalidOperationException($"Embedded map data '{file}' is missing.");
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.GetProperty("features").EnumerateArray()
            .Select(feature =>
            {
                var properties = feature.GetProperty("properties");
                var coordinates = feature.GetProperty("geometry").GetProperty("coordinates");
                return new MapLocation(
                    $"{kind}-{Text(properties, "id")}", kind, serviceId, Text(properties, "name"), detail(properties),
                    coordinates[0].GetDouble(), coordinates[1].GetDouble());
            })
            .ToList();
    }
}
