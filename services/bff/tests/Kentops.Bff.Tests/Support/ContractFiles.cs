using System.Collections.Concurrent;
using System.Text.Json;
using Json.Schema;
using YamlDotNet.Serialization;

namespace Kentops.Bff.Tests.Support;

/// <summary>Loads the repository contracts (contracts/**) by walking up from the test binaries.</summary>
public static class ContractFiles
{
    private static readonly Lazy<string> Root = new(FindRoot);

    // Each schema is registered once: JsonSchema.Net rejects a second registration of the same $id.
    private static readonly ConcurrentDictionary<string, JsonSchema> Schemas = new();

    public static string Path(params string[] parts) => System.IO.Path.Combine([Root.Value, .. parts]);

    /// <summary>Paths declared in an OpenAPI YAML file (keys under `paths`).</summary>
    public static IReadOnlyList<string> OpenApiPaths(string relativeFile)
    {
        var text = File.ReadAllText(Path(relativeFile));
        var document = new DeserializerBuilder().Build().Deserialize<Dictionary<string, object>>(text);
        var paths = (IDictionary<object, object>)document["paths"];
        return paths.Keys.Select(k => k.ToString()!).ToList();
    }

    /// <summary>
    /// Paths whose path item has `x-status: implemented` (contracts v1). Paths marked `planned` land in Phase 4 and are
    /// not enforced yet; a path without `x-status` counts as implemented (v0 files).
    /// </summary>
    public static IReadOnlyList<string> ImplementedOpenApiPaths(string relativeFile)
    {
        var text = File.ReadAllText(Path(relativeFile));
        var document = new DeserializerBuilder().Build().Deserialize<Dictionary<string, object>>(text);
        var paths = (IDictionary<object, object>)document["paths"];
        return paths
            .Where(p => p.Value is not IDictionary<object, object> item
                || !item.TryGetValue("x-status", out var status)
                || string.Equals(status?.ToString(), "implemented", StringComparison.Ordinal))
            .Select(p => p.Key.ToString()!)
            .ToList();
    }

    /// <summary>Validates a JSON document against a schema file in contracts/schemas. Returns the failure text, or null when valid.</summary>
    public static string? ValidationError(string schemaFile, JsonElement instance)
    {
        var schema = Schemas.GetOrAdd(schemaFile, file => JsonSchema.FromText(File.ReadAllText(Path("contracts", "schemas", file))));
        var result = schema.Evaluate(instance);
        if (result.IsValid)
        {
            return null;
        }
        return $"{schemaFile} rejected {instance.GetRawText()}";
    }

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(System.IO.Path.Combine(dir.FullName, "contracts", "internal-api.openapi.yaml")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("contracts/ not found above " + AppContext.BaseDirectory);
    }
}
