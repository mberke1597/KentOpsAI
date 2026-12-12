using Microsoft.AspNetCore.Http;
using StubOdeme.Pool;
using StubOdeme.Telemetry;
using StubOdeme.Web;

namespace StubOdeme.Payments;

public static class PaymentEndpoints
{
    private static readonly TimeSpan AcquireTimeout = TimeSpan.FromSeconds(1);
    private const string PayRoute = "/api/pay";

    public static WebApplication MapStubOdemeEndpoints(this WebApplication app)
    {
        app.MapGet("/", () => Results.Content(IndexPage.Html, "text/html; charset=utf-8"));
        app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
        app.MapPost(PayRoute, PayAsync);

        // Chaos endpoints: called in-cluster only (the Ingress does not route /chaos, see city-manifests).
        app.MapPost("/chaos/leak", (ConnectionPool pool) =>
        {
            pool.EnableLeakMode();
            return Results.Ok(pool.Snapshot());
        });
        app.MapPost("/chaos/reset", (ConnectionPool pool) =>
        {
            pool.Reset();
            return Results.Ok(pool.Snapshot());
        });

        return app;
    }

    private static async Task<IResult> PayAsync(
        HttpContext http,
        ConnectionPool pool,
        PoolMetrics metrics,
        ILogger<PaymentsLogCategory> logger,
        CancellationToken cancellationToken)
    {
        using var scope = logger.BeginScope(new Dictionary<string, object>
        {
            ["http.route"] = PayRoute,
            ["kentops.request_id"] = http.TraceIdentifier,
        });

        var lease = await pool.TryAcquireAsync(AcquireTimeout, cancellationToken);
        if (lease is null)
        {
            metrics.PaymentFailed.Add(1);
            logger.LogError("Payment rejected: {event.name} ({error.type})", "db.pool.exhausted", "PoolExhausted");
            return Results.Json(
                new { status = "rejected", error = "Ödeme şu an işlenemiyor, lütfen tekrar deneyin.", errorType = "PoolExhausted" },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        try
        {
            // Simulated database work while the connection is held.
            await Task.Delay(Random.Shared.Next(50, 151), cancellationToken);
        }
        finally
        {
            lease.Dispose();
        }

        var paymentId = Guid.NewGuid().ToString("N");
        logger.LogInformation("Payment completed: {event.name} {payment.id}", "payment.completed", paymentId);
        return Results.Ok(new { status = "approved", paymentId });
    }
}

/// <summary>Marker type that gives the payment handlers their own log category.</summary>
public sealed class PaymentsLogCategory;
