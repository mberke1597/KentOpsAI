using System.Text.Json;
using Kentops.Bff.Realtime;
using Kentops.Bff.Tests.Support;
using Xunit;

namespace Kentops.Bff.Tests;

/// <summary>Hub routing (typed methods, groups, resource hints), the resourceChanged envelope and the 5 s debouncer.</summary>
public sealed class RealtimeRoutingTests
{
    private const string IncidentId = "3f6b1d8e-5a1c-4c52-9a35-2d7f1e9a0b11";

    private static JsonElement Envelope(string type, object payload) =>
        JsonDocument.Parse(JsonSerializer.Serialize(new { schema = "kentops.incident-event.v1", id = Guid.NewGuid(), ts = DateTimeOffset.UtcNow, type, payload }))
            .RootElement.Clone();

    [Fact]
    public void Plan_AnalysisReady_GoesToIncidentAndTeamGroups_WithResourceHints()
    {
        var plan = IncidentHubRouting.Plan(Envelope("analysis.ready", new { incidentId = IncidentId, team = "odeme" }));

        Assert.Equal("analysis.ready", plan.EventType);
        Assert.Equal("analysisReady", plan.TypedMethod);
        Assert.Equal(new[] { "incident:" + IncidentId, "team:odeme" }, plan.Groups);
        Assert.Equal(new[] { "overview", "summary", "agents" }, plan.Resources);
    }

    [Theory]
    [InlineData("incident.created", "incidentCreated")]
    [InlineData("incident.updated", "incidentUpdated")]
    [InlineData("suggestion.ready", "suggestionReady")]
    [InlineData("fixpr.opened", "fixPrOpened")]
    [InlineData("fixpr.merged", "fixPrMerged")]
    [InlineData("sync.completed", "syncCompleted")]
    [InlineData("incident.resolved", "incidentResolved")]
    [InlineData("skillcard.drafted", "skillCardDrafted")]
    [InlineData("skillcard.approved", "skillCardApproved")]
    [InlineData("chat.message", "chatMessage")]
    public void Plan_MapsEveryContractEventTypeToItsTypedMethod(string type, string method)
    {
        var plan = IncidentHubRouting.Plan(Envelope(type, new { incidentId = IncidentId, team = "odeme" }));

        Assert.Equal(method, plan.TypedMethod);
    }

    [Fact]
    public void Plan_UnknownType_HasNoTypedMethodOrResources_ButKeepsGroups()
    {
        var plan = IncidentHubRouting.Plan(Envelope("some.future.type", new { incidentId = IncidentId, team = "kimlik" }));

        Assert.Null(plan.TypedMethod);
        Assert.Empty(plan.Resources);
        Assert.Equal(new[] { "incident:" + IncidentId, "team:kimlik" }, plan.Groups);
    }

    [Fact]
    public void Plan_WithoutIncidentOrTeam_HasNoGroups()
    {
        var plan = IncidentHubRouting.Plan(Envelope("incident.updated", new { }));

        Assert.Empty(plan.Groups);
        Assert.Equal("incidentUpdated", plan.TypedMethod);
    }

    [Theory]
    [InlineData("incident:3F6B1D8E-5A1C-4C52-9A35-2D7F1E9A0B11", "incident:3f6b1d8e-5a1c-4c52-9a35-2d7f1e9a0b11")]
    [InlineData("team:Odeme", "team:odeme")]
    [InlineData("  team:kimlik-2  ", "team:kimlik-2")]
    [InlineData("incident:not-a-guid", null)]
    [InlineData("team:bad group", null)]
    [InlineData("team:", null)]
    [InlineData("team:-lead", null)]
    [InlineData("user:someone", null)]
    [InlineData("incident", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void NormalizeGroup_AcceptsOnlyIncidentAndTeamNames(string? raw, string? expected)
    {
        Assert.Equal(expected, IncidentHubRouting.NormalizeGroup(raw));
    }

    [Fact]
    public void ResourceChanged_Envelope_IsValidAgainstOpsEventSchema()
    {
        var now = new DateTimeOffset(2026, 12, 12, 14, 33, 0, TimeSpan.Zero);

        var envelope = OpsEventEnvelope.Create("fix-prs", "fixpr.opened", now);

        Assert.Null(ContractFiles.ValidationError("streams-envelope.json", envelope));
        Assert.Equal("kentops.ops-event.v1", envelope.GetProperty("schema").GetString());
        Assert.Equal("resource.changed", envelope.GetProperty("type").GetString());
        var payload = envelope.GetProperty("payload");
        Assert.Null(ContractFiles.ValidationError("ops-event.v1.json", payload));
        Assert.Equal("fix-prs", payload.GetProperty("resource").GetString());
        Assert.Equal("fixpr.opened", payload.GetProperty("reason").GetString());
        Assert.Equal("2026-12-12T14:33:00.000Z", payload.GetProperty("updatedAt").GetString());
    }

    [Fact]
    public void Debouncer_EmitsAtMostOncePerResourcePerWindow_AndHoldsTheLastChange()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.Zero));
        var debouncer = new ResourceChangeDebouncer(clock);

        Assert.Equal(new[] { "overview" }, debouncer.Notify(["overview"]));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(debouncer.Notify(["overview"]));
        Assert.Empty(debouncer.Flush());

        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Empty(debouncer.Flush());

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(new[] { "overview" }, debouncer.Flush());
        Assert.Empty(debouncer.Flush());
    }

    [Fact]
    public void Debouncer_TracksResourcesIndependently_AndDeduplicatesOneCall()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.Zero));
        var debouncer = new ResourceChangeDebouncer(clock);

        Assert.Equal(new[] { "overview", "kpis" }, debouncer.Notify(["overview", "kpis", "overview"]));

        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(new[] { "agents" }, debouncer.Notify(["agents"]));
        Assert.Empty(debouncer.Notify(["kpis"]));

        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(new[] { "kpis" }, debouncer.Flush());
    }

    [Fact]
    public void Debouncer_CustomWindow_IsRespected()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.Zero));
        var debouncer = new ResourceChangeDebouncer(clock, TimeSpan.FromSeconds(1));

        debouncer.Notify(["summary"]);
        clock.Advance(TimeSpan.FromMilliseconds(1000));

        Assert.Equal(new[] { "summary" }, debouncer.Notify(["summary"]));
    }
}
