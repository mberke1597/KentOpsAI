using Kentops.Bff.Infrastructure.Persistence;
using Kentops.Bff.Knowledge;
using Kentops.Bff.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Kentops.Bff.Hosting;

/// <summary>
/// `dotnet Kentops.Bff.dll --reindex`: chunks and embeds Knowledge:Path into knowledge_chunks, then exits 0 (1 on failure).
/// Same work as POST /internal/knowledge/reindex, without a listener. Needs the migrations applied and the gateway up.
/// </summary>
public static class KnowledgeReindexRunner
{
    public const string Flag = "--reindex";

    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            var builder = WebApplication.CreateBuilder(args);
            builder.Services.AddKentOpsPersistence(builder.Configuration);
            builder.Services.AddKentOpsKnowledge(builder.Configuration);
            using var app = builder.Build();

            await using var scope = app.Services.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<KnowledgeIndexer>().ReindexAsync(CancellationToken.None);
            Console.WriteLine($"knowledge reindexed: {result.Chunks} chunks");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"reindex failed: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }
}
