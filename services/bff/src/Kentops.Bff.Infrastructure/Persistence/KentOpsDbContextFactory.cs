using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Kentops.Bff.Infrastructure.Persistence;

/// <summary>
/// Design-time factory used by `dotnet ef migrations add` (no connection is opened).
/// Runtime and `--migrate` use the connection string from configuration.
/// </summary>
public sealed class KentOpsDbContextFactory : IDesignTimeDbContextFactory<KentOpsDbContext>
{
    public KentOpsDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<KentOpsDbContext>()
            .UseNpgsql("Host=localhost;Port=5432;Database=kentops;Username=kentops_bff")
            .Options;
        return new KentOpsDbContext(options);
    }
}
