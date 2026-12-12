using System.Net;
using Kentops.Bff.Auth;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Kentops.Bff.Tests;

/// <summary>Mutating /bff calls are audited with the demo role and team; reads are not.</summary>
public sealed class BffAuditTests : IDisposable
{
    private readonly BffFactory _factory = new();
    private readonly HttpClient _client;

    public BffAuditTests()
    {
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [Fact]
    public async Task MutatingBffCall_IsAuditedWithRoleTeamAndIncident()
    {
        var incidentId = Guid.NewGuid();
        await _factory.WithDbAsync(async db =>
        {
            db.Incidents.Add(new Incident
            {
                Id = incidentId,
                Number = 1,
                Status = IncidentStatus.Analyzing,
                Title = "Odeme",
                Team = "odeme",
                Services = ["odeme-api"],
                Severity = Severity.Critical,
                CreatedAt = _factory.Clock.GetUtcNow(),
                UpdatedAt = _factory.Clock.GetUtcNow(),
            });
            await db.SaveChangesAsync();
        });
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/bff/incidents/{incidentId}/feedback")
        {
            Content = HttpHelpers.Body(new { verdict = "correct" }),
        };
        request.Headers.Add(DemoHeaders.RoleHeader, "yonetici");
        request.Headers.Add(DemoHeaders.TeamHeader, "odeme");

        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var row = await _factory.WithDbAsync(db => db.AuditLog.SingleAsync());
        Assert.Equal("yonetici/odeme", row.Actor);
        Assert.Equal("POST /bff/incidents/{id:guid}/feedback", row.Action);
        Assert.Equal("/bff/incidents/" + incidentId + "/feedback", row.Path);
        Assert.Equal(204, row.StatusCode);
        Assert.Equal(incidentId, row.IncidentId);
    }

    [Fact]
    public async Task MutatingBffCall_WithoutHeaders_IsAuditedAsDashDash()
    {
        var response = await _client.PostAsync("/bff/chat/sessions", HttpHelpers.Body(new { incidentId = (Guid?)null }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var row = await _factory.WithDbAsync(db => db.AuditLog.SingleAsync());
        Assert.Equal("-/-", row.Actor);
        Assert.Equal(201, row.StatusCode);
    }

    [Fact]
    public async Task ReadsOnBff_AreNotAudited()
    {
        await _client.GetAsync("/bff/incidents");
        await _client.GetAsync("/bff/fix-prs");

        Assert.Equal(0, await _factory.WithDbAsync(db => db.AuditLog.CountAsync()));
    }
}
