using Kentops.Bff.Infrastructure.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using StackExchange.Redis;

namespace Kentops.Bff.Infrastructure.Redis;

/// <summary>Answers whether Redis is reachable (used by /readyz).</summary>
public interface IRedisProbe
{
    Task<bool> IsAvailableAsync(CancellationToken cancellationToken);
}

internal sealed class RedisProbe(IConnectionMultiplexer redis) : IRedisProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken)
    {
        if (!redis.IsConnected)
        {
            return false;
        }
        try
        {
            await redis.GetDatabase().PingAsync().WaitAsync(Timeout, cancellationToken);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

public static class RedisRegistration
{
    public const string ConnectionStringKey = "Redis:ConnectionString";

    /// <summary>
    /// Registers the shared multiplexer (abortConnect=false, so startup does not fail while Redis is down), the
    /// stream publisher and the readiness probe.
    /// </summary>
    public static IServiceCollection AddKentOpsRedis(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration[ConnectionStringKey];
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                "Redis__ConnectionString is not set. Provide the StackExchange.Redis connection string via env or appsettings.");
        }

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(CreateOptions(connectionString)));
        services.AddSingleton<IStreamPublisher, RedisStreamPublisher>();
        services.AddSingleton<IRedisProbe, RedisProbe>();
        return services;
    }

    /// <summary>Parses a StackExchange connection string (may contain password=...). Used by the consumer too.</summary>
    public static ConfigurationOptions CreateOptions(string connectionString)
    {
        var options = ConfigurationOptions.Parse(connectionString);
        options.AbortOnConnectFail = false;
        options.ClientName = "kentops-bff";
        return options;
    }
}
