using Kentops.ModelGateway.Ollama;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Kentops.ModelGateway.Tests.Support;

public sealed class GatewaySettings
{
    public string ChatModel { get; set; } = "test-chat:1b";
    public string EmbedModel { get; set; } = "test-embed";
    public int RequestTimeoutSeconds { get; set; } = 10;
    public int DefaultMaxTokens { get; set; } = 512;
    public int MaxTokens { get; set; } = 1024;
    public int MaxConcurrency { get; set; } = 2;
    public int QueueWaitSeconds { get; set; } = 5;
}

/// <summary>Runs the gateway in-process with <see cref="FakeOllama"/> as its Ollama backend.</summary>
public sealed class GatewayFactory(FakeOllama fake, GatewaySettings? settings = null) : WebApplicationFactory<Program>
{
    public FakeOllama Fake { get; } = fake;

    public GatewaySettings Settings { get; } = settings ?? new GatewaySettings();

    public static string PatternsFilePath
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, "contracts", "pii-patterns.yaml");
                if (File.Exists(candidate))
                {
                    return candidate;
                }
                dir = dir.Parent;
            }
            throw new FileNotFoundException("contracts/pii-patterns.yaml not found above the test assembly.");
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("Ollama:BaseUrl", "http://fake-ollama.test");
        builder.UseSetting("Ollama:ChatModel", Settings.ChatModel);
        builder.UseSetting("Ollama:EmbedModel", Settings.EmbedModel);
        builder.UseSetting("Ollama:RequestTimeoutSeconds", Settings.RequestTimeoutSeconds.ToString());
        builder.UseSetting("Gateway:DefaultMaxTokens", Settings.DefaultMaxTokens.ToString());
        builder.UseSetting("Gateway:MaxTokens", Settings.MaxTokens.ToString());
        builder.UseSetting("Gateway:MaxConcurrency", Settings.MaxConcurrency.ToString());
        builder.UseSetting("Gateway:QueueWaitSeconds", Settings.QueueWaitSeconds.ToString());
        builder.UseSetting("Pii:PatternsPath", PatternsFilePath);
        builder.UseSetting("OTEL_SDK_DISABLED", "true");

        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient<OllamaClient>()
                .ConfigurePrimaryHttpMessageHandler(() => Fake);
        });
    }
}
