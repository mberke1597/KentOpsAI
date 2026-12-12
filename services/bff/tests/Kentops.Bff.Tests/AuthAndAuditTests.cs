using System.Net;
using Kentops.Bff.Auth;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Infrastructure.Persistence;
using Kentops.Bff.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Kentops.Bff.Tests;

/// <summary>X-KentOps-Internal-Token enforcement and the audit_log row written for every /internal call.</summary>
public sealed class AuthAndAuditTests : IDisposable
{
    private const string Token = "test-internal-token-123";
    private readonly BffFactory _secured = new(Token);
    private readonly BffFactory _open = new();

    public void Dispose()
    {
        _secured.Dispose();
        _open.Dispose();
    }

    [Fact]
    public async Task InternalEndpoint_WithTokenConfigured_WithoutHeader_Returns401()
    {
        using var client = _secured.CreateClient();

        var response = await client.GetAsync("/internal/incidents");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.True(HttpHelpers.IsProblemJson(response));
    }

    [Fact]
    public async Task InternalEndpoint_WithWrongToken_Returns401()
    {
        using var client = _secured.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/internal/incidents").WithToken("test-internal-token-124");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task InternalEndpoint_WithCorrectToken_Returns200()
    {
        using var client = _secured.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/internal/incidents").WithToken(Token);

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task InternalEndpoint_WithoutConfiguredToken_WorksWithoutHeader()
    {
        using var client = _open.CreateClient();

        var response = await client.GetAsync("/internal/incidents");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task UnauthorizedInternalCall_IsStillAudited()
    {
        using var client = _secured.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/internal/incidents").WithAgent("mirac-agent");

        await client.SendAsync(request);

        var row = await _secured.WithDbAsync(db => db.AuditLog.SingleAsync());
        Assert.Equal("mirac-agent", row.Actor);
        Assert.Equal(401, row.StatusCode);
        Assert.Equal("/internal/incidents", row.Path);
    }

    [Fact]
    public async Task EveryInternalCall_WritesAuditRow_WithAgentActor()
    {
        using var client = _open.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/internal/incidents").WithAgent("monitoring");

        await client.SendAsync(request);
        await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/internal/incidents?status=open").WithAgent("monitoring"));

        var rows = await _open.WithDbAsync(db => db.AuditLog.OrderBy(a => a.Id).ToListAsync());
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal("monitoring", r.Actor));
        Assert.All(rows, r => Assert.Equal(200, r.StatusCode));
        Assert.Equal("GET /internal/incidents", rows[0].Action);
    }

    [Fact]
    public async Task AlertmanagerCall_WithoutAgentHeader_IsAuditedAsAlertmanager_AndIncidentIdIsNull()
    {
        using var client = _open.CreateClient();

        await client.PostAsync("/internal/alerts/alertmanager",
            HttpHelpers.Body(HttpHelpers.AlertmanagerBody("firing", "fp-audit", "2026-12-12T14:33:00Z")));

        var row = await _open.WithDbAsync(db => db.AuditLog.SingleAsync());
        Assert.Equal("alertmanager", row.Actor);
        Assert.Equal(202, row.StatusCode);
        Assert.Null(row.IncidentId);
    }

    [Fact]
    public async Task IncidentCall_RecordsIncidentIdInAuditRow()
    {
        using var client = _open.CreateClient();
        var created = await (await client.PostAsync("/internal/incidents",
            HttpHelpers.Body(new
            {
                title = "t",
                team = "odeme",
                services = new[] { "odeme-api" },
                alertIds = Array.Empty<Guid>(),
                correlation = new { rule = "manual", windowSec = 0 },
            }))).JsonAsync();
        var id = Guid.Parse(created.GetProperty("id").GetString()!);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/internal/incidents/{id}/alerts")
            .WithAgent("monitoring");
        request.Content = HttpHelpers.Body(new { alertIds = new[] { Guid.NewGuid() } });
        await client.SendAsync(request);

        var row = await _open.WithDbAsync(db => db.AuditLog.OrderByDescending(a => a.Id).FirstAsync());
        Assert.Equal(id, row.IncidentId);
        Assert.Equal("monitoring", row.Actor);
        Assert.Equal(400, row.StatusCode);
    }

    [Fact]
    public void TokenComparer_MatchesOnlyTheExactSecret()
    {
        Assert.True(TokenComparer.Matches("abc", "abc"));
        Assert.False(TokenComparer.Matches("abd", "abc"));
        Assert.False(TokenComparer.Matches("", "abc"));
        Assert.False(TokenComparer.Matches("abcd", "abc"));
    }
}
