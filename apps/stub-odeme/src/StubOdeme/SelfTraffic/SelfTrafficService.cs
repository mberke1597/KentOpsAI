namespace StubOdeme.SelfTraffic;

/// <summary>
/// Calls the service's own /api/pay about twice per second so metrics exist without external clients.
/// Keeps running when the pool is exhausted: 503 responses are just recorded.
/// </summary>
public sealed class SelfTrafficService(IHttpClientFactory httpClientFactory, ILogger<SelfTrafficService> logger)
    : BackgroundService
{
    public const string ClientName = "self";
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        var client = httpClientFactory.CreateClient(ClientName);

        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            // Fire and forget: a slow (waiting) request must not slow the tick rate.
            _ = SendPaymentAsync(client, stoppingToken);
        }
    }

    private async Task SendPaymentAsync(HttpClient client, CancellationToken stoppingToken)
    {
        try
        {
            using var response = await client.PostAsync("/api/pay", content: null, stoppingToken).ConfigureAwait(false);
            logger.LogDebug("Self traffic payment answered with {http.response.status_code}", (int)response.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException)
        {
            logger.LogDebug("Self traffic payment failed: {error.type}", ex.GetType().Name);
        }
    }
}
