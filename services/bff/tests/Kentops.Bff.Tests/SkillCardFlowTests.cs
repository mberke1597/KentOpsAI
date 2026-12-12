using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kentops.Bff.Domain.Events;
using Kentops.Bff.Domain.Knowledge;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Kentops.Bff.Tests;

/// <summary>Skill card lifecycle over HTTP: draft, idempotency, approval into the knowledge base, supersede, reject, edits.</summary>
public sealed class SkillCardFlowTests : IDisposable
{
    private readonly BffFactory _factory = new();
    private readonly HttpClient _client;

    public SkillCardFlowTests()
    {
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private static object Card(
        string id,
        int version = 1,
        string status = "draft",
        string? sourceIncidentId = null,
        string title = "Bağlantı sızıntısı: yeni sürümü geri al") => new
    {
        id,
        version,
        title,
        team = "odeme",
        serviceType = "api",
        signature = new { symptoms = new[] { "5xx artışı" }, alertnames = new[] { "OdemeDbPoolSaturation" } },
        rootCause = "Yeni sürümde veritabanı bağlantıları havuza geri verilmiyor.",
        fixSteps = new[] { "Görüntü etiketini önceki sürüme al (GitOps PR)" },
        fixKind = "image_revert",
        status,
        createdBy = "postmortem-agent",
        sourceIncidentId,
    };

    private static HttpRequestMessage Request(HttpMethod method, string url, object? body = null, string? role = "operator", string? team = "odeme")
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = HttpHelpers.Body(body);
        }
        if (role is not null)
        {
            request.Headers.Add("X-KentOps-Role", role);
        }
        if (team is not null)
        {
            request.Headers.Add("X-KentOps-Team", team);
        }
        return request;
    }

    private async Task<HttpResponseMessage> CreateDraftAsync(object card) =>
        await _client.SendAsync(Request(HttpMethod.Post, "/internal/skill-cards", card, role: null, team: null));

    private async Task<HttpResponseMessage> ApproveAsync(string id, string? role = "operator", string? team = "odeme") =>
        await _client.SendAsync(Request(HttpMethod.Post, $"/bff/skill-cards/{id}/approve", role: role, team: team));

    private async Task<string> StatusOfVersionAsync(string id, int version) => await _factory.WithDbAsync(db =>
        db.SkillCardVersions.Where(v => v.CardId == id && v.Version == version).Select(v => v.Status).SingleAsync());

    [Fact]
    public async Task CreateDraft_IsCreated_then_identicalBodyIsOk_and_differentBodyIsConflict()
    {
        var first = await CreateDraftAsync(Card("sc-odeme-db-pool"));
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var stored = await first.JsonAsync();
        Assert.Equal("draft", stored.GetProperty("status").GetString());
        Assert.Equal("postmortem-agent", stored.GetProperty("createdBy").GetString());

        var repeat = await CreateDraftAsync(Card("sc-odeme-db-pool"));
        Assert.Equal(HttpStatusCode.OK, repeat.StatusCode);

        var different = await CreateDraftAsync(Card("sc-odeme-db-pool", title: "Başka başlık"));
        Assert.Equal(HttpStatusCode.Conflict, different.StatusCode);
    }

    [Fact]
    public async Task CreateDraft_RejectsNonDraftStatus_With422()
    {
        var response = await CreateDraftAsync(Card("sc-approved-on-arrival", status: "approved"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task CreateDraft_InvalidBody_IsValidationProblem_NamingTheFields()
    {
        var body = JsonSerializer.SerializeToElement(Card("Bad_ID"));
        var mutated = new Dictionary<string, object?>(JsonSerializer.Deserialize<Dictionary<string, object?>>(body.GetRawText())!)
        {
            ["unknownField"] = "x",
            ["fixSteps"] = Array.Empty<string>(),
        };

        var response = await CreateDraftAsync(mutated);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.JsonAsync();
        var errors = problem.GetProperty("errors");
        Assert.True(errors.TryGetProperty("id", out _));
        Assert.True(errors.TryGetProperty("unknownField", out _));
        Assert.True(errors.TryGetProperty("fixSteps", out _));
    }

    [Fact]
    public async Task CreateDraft_WithSourceIncident_EmitsSkillcardDrafted()
    {
        var incident = await _client.PostAsync("/internal/incidents", HttpHelpers.Body(new
        {
            title = "Ödeme işlemleri başarısız",
            team = "odeme",
            services = new[] { "odeme-api" },
            alertIds = Array.Empty<Guid>(),
            correlation = new { rule = "skillcard-test", windowSec = 0 },
        }));
        var incidentId = (await incident.JsonAsync()).GetProperty("id").GetString()!;

        var response = await CreateDraftAsync(Card("sc-with-incident", sourceIncidentId: incidentId));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var publisher = await _factory.DrainOutboxAsync();
        var drafted = publisher.On(StreamNames.IncidentsEvents)
            .Select(m => m.Root)
            .Where(root => root.GetProperty("type").GetString() == SkillCardEventTypes.Drafted)
            .ToList();
        Assert.Single(drafted);
        Assert.Equal("sc-with-incident", drafted[0].GetProperty("payload").GetProperty("skillCard").GetProperty("id").GetString());
    }

    [Fact]
    public async Task Approve_RequiresOperatorRole_And_TeamHeader()
    {
        await CreateDraftAsync(Card("sc-roles"));

        var noRole = await ApproveAsync("sc-roles", role: null);
        Assert.Equal(HttpStatusCode.Forbidden, noRole.StatusCode);

        var viewer = await ApproveAsync("sc-roles", role: "viewer");
        Assert.Equal(HttpStatusCode.Forbidden, viewer.StatusCode);

        var noTeam = await ApproveAsync("sc-roles", team: null);
        Assert.Equal(HttpStatusCode.BadRequest, noTeam.StatusCode);
    }

    [Fact]
    public async Task Approve_EmbedsTheCard_AndOnlyThenItIsSearchable()
    {
        await CreateDraftAsync(Card("sc-approve"));
        using var scope = _factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<Kentops.Bff.Services.SimilarKnowledgeService>();
        var filter = new KnowledgeSearchFilter(SourceTypes: [KnowledgeSourceTypes.SkillCard]);

        var beforeApproval = await service.FindAsync("Bağlantı sızıntısı", filter, CancellationToken.None);
        Assert.Empty(beforeApproval);

        var approved = await ApproveAsync("sc-approve");
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var body = await approved.JsonAsync();
        Assert.Equal("approved", body.GetProperty("status").GetString());
        Assert.Equal("odeme/operator", body.GetProperty("card").GetProperty("approvedBy").GetString());
        Assert.Equal("Bağlantı sızıntısı: yeni sürümü geri al. 5xx artışı. Yeni sürümde veritabanı bağlantıları havuza geri verilmiyor.",
            body.GetProperty("card").GetProperty("embeddingText").GetString());

        var afterApproval = await service.FindAsync("Bağlantı sızıntısı", filter, CancellationToken.None);
        var hit = Assert.Single(afterApproval);
        Assert.Equal("sc-approve", hit.SourceId);
        Assert.Equal(1, hit.Version);
    }

    [Fact]
    public async Task Approve_EmitsSkillcardApproved_WhenSourceIncidentExists()
    {
        var incident = await _client.PostAsync("/internal/incidents", HttpHelpers.Body(new
        {
            title = "Ödeme gecikmesi",
            team = "odeme",
            services = new[] { "odeme-api" },
            alertIds = Array.Empty<Guid>(),
            correlation = new { rule = "skillcard-approve", windowSec = 0 },
        }));
        var incidentId = (await incident.JsonAsync()).GetProperty("id").GetString()!;
        await CreateDraftAsync(Card("sc-approve-event", sourceIncidentId: incidentId));

        await ApproveAsync("sc-approve-event");

        var publisher = await _factory.DrainOutboxAsync();
        var types = publisher.On(StreamNames.IncidentsEvents).Select(m => m.Root.GetProperty("type").GetString()).ToList();
        Assert.Contains(SkillCardEventTypes.Approved, types);
    }

    [Fact]
    public async Task Approve_SupersedesPreviousVersion_AndDropsItsChunks()
    {
        await CreateDraftAsync(Card("sc-supersede", version: 1));
        await ApproveAsync("sc-supersede");
        await CreateDraftAsync(Card("sc-supersede", version: 2, title: "Güncel başlık"));

        var secondApproval = await ApproveAsync("sc-supersede");

        Assert.Equal(HttpStatusCode.OK, secondApproval.StatusCode);
        Assert.Equal(SkillCardStatus.Superseded, await StatusOfVersionAsync("sc-supersede", 1));
        Assert.Equal(SkillCardStatus.Approved, await StatusOfVersionAsync("sc-supersede", 2));

        var chunks = _factory.Knowledge.All.Where(c => c.SourceId == "sc-supersede").ToList();
        Assert.Single(chunks);
        Assert.Equal(2, chunks[0].Version);
    }

    [Fact]
    public async Task Reject_OnlyDrafts_AndRejectedCardsNeverReachTheKnowledgeBase()
    {
        await CreateDraftAsync(Card("sc-reject"));
        var rejected = await _client.SendAsync(Request(HttpMethod.Post, "/bff/skill-cards/sc-reject/reject"));
        Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
        Assert.Equal("rejected", (await rejected.JsonAsync()).GetProperty("status").GetString());

        var rejectAgain = await _client.SendAsync(Request(HttpMethod.Post, "/bff/skill-cards/sc-reject/reject"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejectAgain.StatusCode);

        var approveAfterReject = await ApproveAsync("sc-reject");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, approveAfterReject.StatusCode);
        Assert.Empty(_factory.Knowledge.All);
    }

    [Fact]
    public async Task Update_IsDraftOnly_RequiresOperator_KeepsRevisions()
    {
        await CreateDraftAsync(Card("sc-edit"));

        var edited = await _client.SendAsync(Request(HttpMethod.Put, "/bff/skill-cards/sc-edit", Card("sc-edit", title: "Düzeltilmiş başlık")));
        Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
        Assert.Equal("Düzeltilmiş başlık", (await edited.JsonAsync()).GetProperty("card").GetProperty("title").GetString());
        var revision = await _factory.WithDbAsync(db => db.SkillCardVersions.Where(v => v.CardId == "sc-edit").Select(v => v.Revision).SingleAsync());
        Assert.Equal(1, revision);

        var noRole = await _client.SendAsync(Request(HttpMethod.Put, "/bff/skill-cards/sc-edit", Card("sc-edit"), role: null));
        Assert.Equal(HttpStatusCode.Forbidden, noRole.StatusCode);

        var mismatch = await _client.SendAsync(Request(HttpMethod.Put, "/bff/skill-cards/sc-edit", Card("sc-other")));
        Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);

        await ApproveAsync("sc-edit");
        var afterApproval = await _client.SendAsync(Request(HttpMethod.Put, "/bff/skill-cards/sc-edit", Card("sc-edit", title: "Geç")));
        Assert.Equal(HttpStatusCode.Conflict, afterApproval.StatusCode);
    }

    [Fact]
    public async Task List_FiltersByStatusAndTeam_AndRejectsUnknownStatus()
    {
        await CreateDraftAsync(Card("sc-list-draft"));
        await CreateDraftAsync(Card("sc-list-approved"));
        await ApproveAsync("sc-list-approved");

        var approved = await (await _client.GetAsync("/bff/skill-cards?status=approved")).JsonAsync();
        Assert.Equal(1, approved.GetArrayLength());
        Assert.Equal("sc-list-approved", approved[0].GetProperty("id").GetString());

        var odeme = await (await _client.GetAsync("/bff/skill-cards?team=odeme")).JsonAsync();
        Assert.Equal(2, odeme.GetArrayLength());

        var unknown = await _client.GetAsync("/bff/skill-cards?status=bogus");
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);

        var missing = await _client.GetAsync("/bff/skill-cards/sc-does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Approve_WhenDimensionDisagrees_FailsAndTheCardStaysDraft()
    {
        await CreateDraftAsync(Card("sc-dim"));
        _factory.Knowledge.Dimension = 4;

        var response = await ApproveAsync("sc-dim");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var status = await _factory.WithDbAsync(db => db.SkillCards.Where(c => c.Id == "sc-dim").Select(c => c.Status).SingleAsync());
        Assert.Equal("draft", status);
    }

    [Fact]
    public async Task Approve_WhenGatewayIsDown_IsServiceUnavailable_AndNothingIsStored()
    {
        await CreateDraftAsync(Card("sc-gateway"));
        _factory.Embeddings.Failing = true;

        var response = await ApproveAsync("sc-gateway");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Empty(_factory.Knowledge.All);
    }
}
