using System.Net;
using Kentops.Bff.Domain.Events;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Tests.Support;
using Kentops.Bff.Workers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Kentops.Bff.Tests;

/// <summary>Transactional outbox: rows written with the domain change, ordered and idempotent drain, retry on XADD failure.</summary>
public sealed class OutboxTests : IDisposable
{
    private readonly BffFactory _factory = new();
    private readonly HttpClient _client;

    public OutboxTests()
    {
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private OutboxPublisher Publisher => _factory.Services.GetRequiredService<OutboxPublisher>();

    private async Task<HttpResponseMessage> CreateIncidentAsync(string title) => await _client.PostAsync("/internal/incidents",
        HttpHelpers.Body(new
        {
            title,
            team = "odeme",
            services = new[] { "odeme-api" },
            alertIds = Array.Empty<Guid>(),
            correlation = new { rule = "manual", windowSec = 0 },
        }));

    private Task<List<OutboxMessage>> OutboxRowsAsync() =>
        _factory.WithDbAsync(db => db.Outbox.OrderBy(m => m.Seq).ToListAsync());

    [Fact]
    public async Task IncidentAndOutboxRow_AreWrittenTogether_AndNothingIsPublishedYet()
    {
        var response = await CreateIncidentAsync("atomik");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var incidentId = (await response.JsonAsync()).GetProperty("id").GetString();

        Assert.Equal(1, await _factory.WithDbAsync(db => db.Incidents.CountAsync()));
        var row = Assert.Single(await OutboxRowsAsync());
        Assert.Equal(StreamNames.IncidentsEvents, row.Stream);
        Assert.Equal(StreamSchemas.IncidentEvent, row.Schema);
        Assert.Equal(StreamSchemas.IncidentCreated, row.Type);
        Assert.Null(row.PublishedAt);
        Assert.Equal(0, row.Attempts);
        Assert.Equal(incidentId, System.Text.Json.JsonDocument.Parse(row.Payload).RootElement.GetProperty("payload").GetProperty("incidentId").GetString());
        Assert.Empty(_factory.Publisher.All);
    }

    [Fact]
    public async Task Drain_PublishesRowsInOrder_UsesTheStoredEnvelopeId_AndMarksThemPublished()
    {
        await _client.PostAsync("/internal/alerts/alertmanager",
            HttpHelpers.Body(HttpHelpers.AlertmanagerBody("firing", "fp-outbox", "2026-12-12T14:33:00Z")));
        var created = await (await CreateIncidentAsync("sira")).JsonAsync();
        await _client.PostAsync($"/internal/incidents/{created.GetProperty("id").GetString()}/analysis",
            HttpHelpers.Body(new
            {
                hypothesis = "h",
                plainSummaryTr = "ozet",
                confidence = 0.5,
                needsReview = false,
                evidenceIds = Array.Empty<string>(),
                model = "m",
            }));

        var published = await Publisher.DrainOnceAsync();

        Assert.Equal(3, published);
        var types = _factory.Publisher.All.Select(m => m.Root.GetProperty("type").GetString()).ToList();
        Assert.Equal(new[] { "alert.firing", "incident.created", "analysis.ready" }, types);

        var rows = await OutboxRowsAsync();
        Assert.All(rows, row => Assert.NotNull(row.PublishedAt));
        Assert.All(rows, row => Assert.Equal(0, row.Attempts));
        // The stream message carries the same envelope id as its outbox row.
        for (var i = 0; i < rows.Count; i++)
        {
            Assert.Equal(rows[i].Id.ToString(), _factory.Publisher.All[i].Root.GetProperty("id").GetString());
        }
    }

    [Fact]
    public async Task Drain_TwiceDoesNotPublishTheSameRowAgain()
    {
        await CreateIncidentAsync("bir kez");

        Assert.Equal(1, await Publisher.DrainOnceAsync());
        Assert.Equal(0, await Publisher.DrainOnceAsync());
        Assert.Single(_factory.Publisher.All);
    }

    [Fact]
    public async Task FailedPublish_IncrementsAttempts_KeepsRowPending_AndRetriesOnNextDrain()
    {
        await CreateIncidentAsync("hata");
        _factory.Publisher.Failing = true;

        Assert.Equal(0, await Publisher.DrainOnceAsync());

        var failed = Assert.Single(await OutboxRowsAsync());
        Assert.Null(failed.PublishedAt);
        Assert.Equal(1, failed.Attempts);
        Assert.Empty(_factory.Publisher.All);

        _factory.Publisher.Failing = false;

        Assert.Equal(1, await Publisher.DrainOnceAsync());
        var retried = Assert.Single(await OutboxRowsAsync());
        Assert.NotNull(retried.PublishedAt);
        Assert.Equal(1, retried.Attempts);
        Assert.Single(_factory.Publisher.All);
    }

    [Fact]
    public async Task FailedPublish_DoesNotOvertakeEarlierRows()
    {
        await CreateIncidentAsync("ilk");
        _factory.Publisher.Failing = true;
        await Publisher.DrainOnceAsync();
        await CreateIncidentAsync("ikinci");

        _factory.Publisher.Failing = false;
        await Publisher.DrainOnceAsync();

        var titles = _factory.Publisher.All.Select(m => m.Root.GetProperty("payload").GetProperty("title").GetString()).ToList();
        Assert.Equal(new[] { "ilk", "ikinci" }, titles);
    }
}
