using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Kentops.Bff.Infrastructure.Persistence;

/// <summary>Assigns incident numbers from the database sequence (INC-0001, INC-0002, ...).</summary>
public interface IIncidentNumberSource
{
    Task<int> NextAsync(CancellationToken cancellationToken);
}

/// <summary>Production implementation: nextval on the Postgres sequence incident_number_seq.</summary>
internal sealed class PostgresIncidentNumberSource(KentOpsDbContext db) : IIncidentNumberSource
{
    public async Task<int> NextAsync(CancellationToken cancellationToken)
    {
        var value = await db.Database
            .SqlQuery<long>($"SELECT nextval('incident_number_seq') AS \"Value\"")
            .SingleAsync(cancellationToken);
        return checked((int)value);
    }
}

public static class DbErrors
{
    /// <summary>Postgres SQLSTATE 23505 (unique_violation) behind a failed SaveChanges. Never true on InMemory.</summary>
    public static bool IsUniqueViolation(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: "23505" };
}

public static class PersistenceRegistration
{
    public const string ConnectionStringName = "Postgres";

    /// <summary>Registers the DbContext on Npgsql. The connection string is required (fails fast when missing).</summary>
    public static IServiceCollection AddKentOpsPersistence(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString(ConnectionStringName);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                "ConnectionStrings__Postgres is not set. Provide the Postgres connection string via env or appsettings.");
        }

        services.AddDbContext<KentOpsDbContext>(options => options.UseNpgsql(connectionString));
        services.AddScoped<IIncidentNumberSource, PostgresIncidentNumberSource>();
        return services;
    }
}
