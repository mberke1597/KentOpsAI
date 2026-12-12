using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Kentops.ModelGateway.Pii;
using Kentops.ModelGateway.Tests.Support;

namespace Kentops.ModelGateway.Tests;

public sealed class MetricsAndPiiTests
{
    private static object ChatBody(string agent, string task, string content) => new
    {
        agent,
        task,
        messages = new[] { new { role = "user", content } },
    };

    [Fact]
    public async Task Metrics_ChatIncrementsRequestTokenLatencyAndPiiCounters()
    {
        var fake = new FakeOllama();
        using var factory = new GatewayFactory(fake);
        using var client = factory.CreateClient();

        var chat = await client.PostAsJsonAsync("/v1/chat",
            ChatBody("metrics-agent-1", "triage", "ornek@example.com"));
        Assert.Equal(System.Net.HttpStatusCode.OK, chat.StatusCode);

        var metrics = await client.GetStringAsync("/metrics");

        Assert.Matches(new Regex(@"kentops_llm_requests_total\{agent=""metrics-agent-1"",model=""test-chat:1b"",task=""triage"",outcome=""ok""\} 1"), metrics);
        Assert.Matches(new Regex(@"kentops_llm_tokens_total\{agent=""metrics-agent-1"",model=""test-chat:1b"",direction=""prompt""\} 11"), metrics);
        Assert.Matches(new Regex(@"kentops_llm_tokens_total\{agent=""metrics-agent-1"",model=""test-chat:1b"",direction=""completion""\} 7"), metrics);
        Assert.Matches(new Regex(@"kentops_llm_gpu_seconds_total\{agent=""metrics-agent-1"",model=""test-chat:1b""\} 0\.003"), metrics);
        Assert.Matches(new Regex(@"kentops_llm_latency_seconds_bucket\{agent=""metrics-agent-1"",model=""test-chat:1b"",le=""\+Inf""\} 1"), metrics);
        Assert.Matches(new Regex(@"kentops_llm_pii_masked_total\{kind=""EMAIL""\} \d+"), metrics);
    }

    [Fact]
    public async Task Metrics_TimeoutOutcomeIsCounted()
    {
        var fake = new FakeOllama
        {
            ChatScript = async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return FakeOllama.Json(FakeOllama.ChatBodyJson);
            },
        };
        using var factory = new GatewayFactory(fake, new GatewaySettings { RequestTimeoutSeconds = 1 });
        using var client = factory.CreateClient();

        var timeout = await client.PostAsJsonAsync("/v1/chat", ChatBody("metrics-agent-2", "timeout-task", "x"));
        Assert.Equal(System.Net.HttpStatusCode.GatewayTimeout, timeout.StatusCode);

        var metrics = await client.GetStringAsync("/metrics");
        Assert.Matches(new Regex(@"kentops_llm_requests_total\{agent=""metrics-agent-2"",model=""test-chat:1b"",task=""timeout-task"",outcome=""timeout""\} 1"), metrics);
    }

    [Fact]
    public async Task Metrics_ExternalCallsCounterIsExportedAsZero()
    {
        using var factory = new GatewayFactory(new FakeOllama());
        using var client = factory.CreateClient();

        var metrics = await client.GetStringAsync("/metrics");

        Assert.Matches(new Regex(@"(?m)^kentops_llm_external_calls_total 0$"), metrics);
    }

    [Theory]
    [MemberData(nameof(PiiExamples))]
    public void PiiPatterns_AllContractExamplesMaskAsDocumented(string input, string expected)
    {
        var yaml = File.ReadAllText(GatewayFactory.PatternsFilePath);

        var masker = PiiMasker.FromYaml(yaml);

        Assert.Equal(expected, masker.Mask(input, new Dictionary<string, int>()));
    }

    [Fact]
    public void PiiMasker_CountsEachKindOnce_PerReplacement()
    {
        var masker = PiiMasker.FromYaml(File.ReadAllText(GatewayFactory.PatternsFilePath));
        var counts = new Dictionary<string, int>();

        var output = masker.Mask("a@example.com b@example.com 10.1.2.3", counts);

        Assert.Equal("[EMAIL] [EMAIL] [IP]", output);
        Assert.Equal(2, counts["EMAIL"]);
        Assert.Equal(1, counts["IP"]);
    }

    [Fact]
    public void PiiPatternFile_HasExamplesForEveryKind()
    {
        var file = PiiMasker.LoadFile(File.ReadAllText(GatewayFactory.PatternsFilePath));
        var kinds = file.Patterns.Select(p => p.Kind).ToHashSet();

        Assert.Equal(new[] { "EMAIL", "IBAN", "PHONE", "TCKN", "IP", "PLATE" }.OrderBy(k => k),
            kinds.OrderBy(k => k));
        Assert.True(file.Examples.Count >= 4);
    }

    public static IEnumerable<object[]> PiiExamples()
    {
        var file = PiiMasker.LoadFile(File.ReadAllText(GatewayFactory.PatternsFilePath));
        foreach (var example in file.Examples)
        {
            yield return [example.Input, example.Output];
        }
    }
}
