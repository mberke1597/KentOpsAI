using System.Text.RegularExpressions;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Kentops.ModelGateway.Pii;

/// <summary>Second masking pass. Patterns come from contracts/pii-patterns.yaml, applied in file order.</summary>
public sealed class PiiMasker
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    private readonly IReadOnlyList<CompiledPattern> _patterns;

    private PiiMasker(IReadOnlyList<CompiledPattern> patterns)
    {
        _patterns = patterns;
    }

    public static PiiMasker FromFile(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("PII pattern file not found. Check Pii:PatternsPath.", path);
        }
        return FromYaml(File.ReadAllText(path));
    }

    public static PiiMasker FromYaml(string yaml)
    {
        var file = LoadFile(yaml);
        var compiled = file.Patterns.Select(p => new CompiledPattern(
            p.Kind,
            new Regex(p.Regex, RegexOptions.Compiled | RegexOptions.CultureInvariant, MatchTimeout),
            p.Replacement)).ToList();
        return new PiiMasker(compiled);
    }

    /// <summary>Parses the shared pattern file (also used by tests to read its examples).</summary>
    public static PiiPatternFile LoadFile(string yaml)
    {
        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build();
        return deserializer.Deserialize<PiiPatternFile>(yaml)
            ?? throw new InvalidOperationException("PII pattern file is empty.");
    }

    /// <summary>
    /// Masks <paramref name="input"/>. Adds the number of replacements per kind to <paramref name="countsByKind"/>.
    /// </summary>
    public string Mask(string input, IDictionary<string, int> countsByKind)
    {
        var text = input;
        foreach (var pattern in _patterns)
        {
            text = pattern.Regex.Replace(text, m =>
            {
                countsByKind[pattern.Kind] = countsByKind.TryGetValue(pattern.Kind, out var n) ? n + 1 : 1;
                return pattern.Replacement;
            });
        }
        return text;
    }

    private sealed record CompiledPattern(string Kind, Regex Regex, string Replacement);
}

public sealed class PiiPatternFile
{
    public int Version { get; set; }

    public List<PiiPatternEntry> Patterns { get; set; } = [];

    public List<PiiExample> Examples { get; set; } = [];
}

public sealed class PiiPatternEntry
{
    public string Id { get; set; } = "";

    public string Kind { get; set; } = "";

    public string Regex { get; set; } = "";

    public string Replacement { get; set; } = "";
}

public sealed class PiiExample
{
    public string Input { get; set; } = "";

    public string Output { get; set; } = "";
}
