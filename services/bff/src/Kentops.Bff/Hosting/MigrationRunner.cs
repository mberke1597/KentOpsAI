using Kentops.Bff.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Kentops.Bff.Hosting;

/// <summary>
/// `dotnet Kentops.Bff.dll --migrate`: applies the EF Core migrations and exits 0 on success, 1 on failure.
/// Starts no hosted services, no Redis and no HTTP listener. Used by the bff-migrations Job.
/// </summary>
public static class MigrationRunner
{
    public const string Flag = "--migrate";

    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            var builder = WebApplication.CreateBuilder(args);
            builder.Services.AddKentOpsPersistence(builder.Configuration);
            using var app = builder.Build();

            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<KentOpsDbContext>();
            await db.Database.MigrateAsync();
            Console.WriteLine("migrations applied");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"migration failed: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }
}
