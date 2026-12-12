using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kentops.Bff.Domain.Knowledge;

/// <summary>Front matter fields of a corpus file (runbooks, postmortems, alert rules).</summary>
public sealed record CorpusDocument(string Id, string Title, string? Team, string? ServiceType, IReadOnlyList<string> Alertnames, IReadOnlyList<string> Tags);

/// <summary>One chunk of a corpus file, before embedding.</summary>
public sealed record MarkdownChunk(int Index, string Text, string MetadataJson);

/// <summary>
/// Splits a markdown corpus file into chunks: the YAML front matter becomes metadata, each `## ` section is a chunk,
/// and sections longer than <see cref="MaxChars"/> are packed by paragraph. Pure string work, no I/O.
/// </summary>
public static class MarkdownChunker
{
    public const int MaxChars = 1500;

    public static CorpusDocument ParseFrontMatter(string fileName, string text, out string body)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var start = 0;
        if (lines.Length > 0 && lines[0].Trim() == "---")
        {
            var end = Array.FindIndex(lines, 1, l => l.Trim() == "---");
            if (end > 0)
            {
                for (var i = 1; i < end; i++)
                {
                    var colon = lines[i].IndexOf(':', StringComparison.Ordinal);
                    if (colon > 0)
                    {
                        values[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim().Trim('"', '\'');
                    }
                }
                start = end + 1;
            }
        }
        body = string.Join('\n', lines.Skip(start));

        var id = values.GetValueOrDefault("id") ?? System.IO.Path.GetFileNameWithoutExtension(fileName);
        var title = values.GetValueOrDefault("title") ?? id;
        return new CorpusDocument(
            id,
            title,
            NullIfBlank(values.GetValueOrDefault("team")),
            NullIfBlank(values.GetValueOrDefault("serviceType")),
            ParseList(values.GetValueOrDefault("alertnames")),
            ParseList(values.GetValueOrDefault("tags")));
    }

    /// <summary>Chunks one file. The title is kept in front of every chunk so that the embedding carries it.</summary>
    public static IReadOnlyList<MarkdownChunk> Chunk(string fileName, string text, string sourceType)
    {
        var doc = ParseFrontMatter(fileName, text, out var body);
        var sections = new List<string>();
        var current = new StringBuilder();
        foreach (var line in body.Split('\n'))
        {
            if (line.StartsWith("## ", StringComparison.Ordinal) && current.Length > 0)
            {
                sections.Add(current.ToString().Trim());
                current.Clear();
            }
            current.Append(line).Append('\n');
        }
        if (current.Length > 0)
        {
            sections.Add(current.ToString().Trim());
        }

        var metadata = JsonSerializer.Serialize(new
        {
            id = doc.Id,
            title = doc.Title,
            serviceType = doc.ServiceType,
            alertnames = doc.Alertnames,
            tags = doc.Tags,
            sourceType,
        });

        return sections
            .SelectMany(Pack)
            .Where(piece => piece.Length > 0)
            .Select((piece, index) => new MarkdownChunk(index, $"# {doc.Title}\n\n{piece}", metadata))
            .ToList();
    }

    /// <summary>Team of a corpus file, read from its front matter (null when absent).</summary>
    public static string? TeamOf(string fileName, string text) => ParseFrontMatter(fileName, text, out _).Team;

    /// <summary>Hash of source + chunk position + text: a changed chunk gets a new key, an unchanged one keeps its row.</summary>
    public static string ContentHash(string sourceType, string sourceId, int chunkIndex, string text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{sourceType}|{sourceId}|{chunkIndex}|{text}"));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static IEnumerable<string> Pack(string section)
    {
        if (section.Length <= MaxChars)
        {
            yield return section;
            yield break;
        }

        var buffer = new StringBuilder();
        foreach (var paragraph in section.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            if (buffer.Length > 0 && buffer.Length + paragraph.Length + 2 > MaxChars)
            {
                yield return buffer.ToString().Trim();
                buffer.Clear();
            }
            buffer.Append(paragraph).Append("\n\n");
        }
        if (buffer.Length > 0)
        {
            yield return buffer.ToString().Trim();
        }
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Parses an inline YAML list such as [a, b, c]. Empty or missing gives an empty list.</summary>
    private static IReadOnlyList<string> ParseList(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }
        var inner = raw.Trim().TrimStart('[').TrimEnd(']');
        return inner.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.Trim('"', '\''))
            .Where(s => s.Length > 0)
            .ToList();
    }
}
