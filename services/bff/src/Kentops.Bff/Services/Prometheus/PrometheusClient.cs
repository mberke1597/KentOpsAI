using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Kentops.Bff.Services.Prometheus;

/// <summary>Prometheus endpoint and client settings. Bound from the `Prometheus` section (env: Prometheus__Url, ...).</summary>
public sealed class PrometheusOptions
{
    public const string SectionName = "Prometheus";
    public const string DefaultUrl = "http://prometheus.observability.svc:9090";

    public string Url { get; set; } = DefaultUrl;

    /// <summary>Per request timeout. A slow Prometheus must not hold the dashboard endpoints.</summary>
    public double TimeoutSeconds { get; set; } = 2;

    /// <summary>How long a query result (including an unavailable one) is reused.</summary>
    public double CacheSeconds { get; set; } = 10;
}

/// <summary>
/// HTTP implementation of <see cref="IPrometheusClient"/> (GET /api/v1/query and /api/v1/query_range). Any transport
/// error, timeout or non-success answer is logged and returned as null; it never throws to the caller.
/// </summary>
public sealed class PrometheusClient(
    HttpClient http,
    IMemoryCache cache,
    IOptions<PrometheusOptions> options,
    ILogger<PrometheusClient> logger) : IPrometheusClient
{
    private readonly PrometheusOptions _options = options.Value;

    public Task<IReadOnlyList<PromSample>?> InstantAsync(string query, CancellationToken cancellationToken) =>
        Cached($"instant|{query}", cancellationToken, ct =>
        {
            var url = BuildUrl("api/v1/query", ("query", query));
            return SendAsync<IReadOnlyList<PromSample>>(url, ParseVector, ct);
        });

    public Task<IReadOnlyList<PromSeries>?> RangeAsync(
        string query, DateTimeOffset start, DateTimeOffset end, TimeSpan step, CancellationToken cancellationToken) =>
        Cached($"range|{query}|{start.ToUnixTimeSeconds()}|{end.ToUnixTimeSeconds()}|{(long)step.TotalSeconds}", cancellationToken, ct =>
        {
            var url = BuildUrl(
                "api/v1/query_range",
                ("query", query),
                ("start", start.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)),
                ("end", end.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)),
                ("step", ((long)step.TotalSeconds).ToString(CultureInfo.InvariantCulture)));
            return SendAsync<IReadOnlyList<PromSeries>>(url, ParseMatrix, ct);
        });

    private async Task<T?> Cached<T>(string key, CancellationToken cancellationToken, Func<CancellationToken, Task<T?>> load)
        where T : class
    {
        if (cache.TryGetValue(key, out T? cached))
        {
            return cached;
        }

        var value = await load(cancellationToken);
        cache.Set(key, value, TimeSpan.FromSeconds(_options.CacheSeconds));
        return value;
    }

    private string BuildUrl(string path, params (string Key, string Value)[] parameters)
    {
        var query = string.Join("&", parameters.Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value)}"));
        return $"{_options.Url.TrimEnd('/')}/{path}?{query}";
    }

    private async Task<T?> SendAsync<T>(string url, Func<JsonElement, T?> parse, CancellationToken cancellationToken)
        where T : class
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(_options.TimeoutSeconds));
        try
        {
            using var response = await http.GetAsync(url, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Prometheus answered {StatusCode}; metrics are unavailable for this request.", (int)response.StatusCode);
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token);
            var root = document.RootElement;
            if (!root.TryGetProperty("status", out var status) || status.GetString() != "success")
            {
                logger.LogWarning("Prometheus query failed; metrics are unavailable for this request.");
                return null;
            }

            return parse(root.GetProperty("data"));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Prometheus query timed out after {Seconds}s.", _options.TimeoutSeconds);
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException or FormatException)
        {
            logger.LogWarning(ex, "Prometheus is unreachable or answered an unexpected payload.");
            return null;
        }
    }

    private static IReadOnlyList<PromSample> ParseVector(JsonElement data)
    {
        var samples = new List<PromSample>();
        foreach (var result in data.GetProperty("result").EnumerateArray())
        {
            var value = result.GetProperty("value");
            var number = ParseValue(value[1].GetString());
            if (double.IsNaN(number))
            {
                continue;
            }

            samples.Add(new PromSample(
                ParseLabels(result),
                number,
                FromUnixSeconds(value[0].GetDouble())));
        }
        return samples;
    }

    private static IReadOnlyList<PromSeries> ParseMatrix(JsonElement data)
    {
        var series = new List<PromSeries>();
        foreach (var result in data.GetProperty("result").EnumerateArray())
        {
            var points = new List<PromPoint>();
            foreach (var pair in result.GetProperty("values").EnumerateArray())
            {
                var number = ParseValue(pair[1].GetString());
                if (double.IsNaN(number))
                {
                    continue;
                }
                points.Add(new PromPoint(FromUnixSeconds(pair[0].GetDouble()), number));
            }
            series.Add(new PromSeries(ParseLabels(result), points));
        }
        return series;
    }

    private static IReadOnlyDictionary<string, string> ParseLabels(JsonElement result)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var label in result.GetProperty("metric").EnumerateObject())
        {
            labels[label.Name] = label.Value.GetString() ?? string.Empty;
        }
        return labels;
    }

    /// <summary>Prometheus sample values are strings: plain numbers, or NaN, +Inf and -Inf.</summary>
    internal static double ParseValue(string? text) => text switch
    {
        "NaN" or null => double.NaN,
        "+Inf" => double.PositiveInfinity,
        "-Inf" => double.NegativeInfinity,
        _ => double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture),
    };

    private static DateTimeOffset FromUnixSeconds(double seconds) =>
        DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(seconds * 1000, MidpointRounding.AwayFromZero));
}
