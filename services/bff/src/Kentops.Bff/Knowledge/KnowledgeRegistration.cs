using Kentops.Bff.Domain.Knowledge;
using Kentops.Bff.Infrastructure.Knowledge;
using Kentops.Bff.Infrastructure.Persistence;
using Kentops.Bff.Services;
using Microsoft.Extensions.Options;

namespace Kentops.Bff.Knowledge;

/// <summary>Registers the knowledge base: gateway embeddings, the pgvector store, skill cards and the indexer.</summary>
public static class KnowledgeRegistration
{
    public static IServiceCollection AddKentOpsKnowledge(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<EmbeddingOptions>(configuration.GetSection(EmbeddingOptions.SectionName));
        services.Configure<KnowledgeOptions>(configuration.GetSection(KnowledgeOptions.SectionName));
        services.Configure<ModelGatewayOptions>(configuration.GetSection(ModelGatewayOptions.SectionName));

        services.AddHttpClient<IEmbeddingClient, GatewayEmbeddingClient>((provider, client) =>
        {
            client.BaseAddress = new Uri(provider.GetRequiredService<IOptions<ModelGatewayOptions>>().Value.Url);
            client.Timeout = TimeSpan.FromSeconds(120);
        });

        services.AddSingleton(provider => provider.GetRequiredService<IOptions<EmbeddingOptions>>().Value);
        services.AddScoped<IKnowledgeStore>(provider => new PostgresKnowledgeStore(
            provider.GetRequiredService<KentOpsDbContext>(),
            provider.GetRequiredService<IOptions<EmbeddingOptions>>().Value));
        services.AddScoped<VerifiedEmbedder>();
        services.AddScoped<KnowledgeIndexer>();
        services.AddScoped<SimilarKnowledgeService>();
        services.AddScoped<SkillCardService>();
        return services;
    }
}
