using System.Text.Json;
using Kentops.Bff.Domain.Events;
using Kentops.Bff.Domain.Json;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Domain.Rules;
using Kentops.Bff.Infrastructure.Messaging;
using Kentops.Bff.Infrastructure.Persistence;
using Kentops.Bff.Workers;
using StackExchange.Redis;
using Xunit;

namespace Kentops.Bff.Tests;

/// <summary>Pure rules and conventions that do not need a host.</summary>
public sealed class DomainRulesTests
{
    [Fact]
    public void MaxSeverity_PicksHighest_OrFallsBackWhenEmpty()
    {
        Assert.Equal(Severity.Critical, SeverityRules.MaxOr([Severity.Info, Severity.Critical, Severity.Warning], Severity.Warning));
        Assert.Equal(Severity.Warning, SeverityRules.MaxOr([], Severity.Warning));
        Assert.Equal(Severity.Info, SeverityRules.MaxOr([Severity.Info], Severity.Warning));
    }

    [Theory]
    [InlineData(0.0, true)]
    [InlineData(1.0, true)]
    [InlineData(0.82, true)]
    [InlineData(-0.01, false)]
    [InlineData(1.01, false)]
    [InlineData(double.NaN, false)]
    [InlineData(double.PositiveInfinity, false)]
    public void Confidence_IsValidOnlyInClosedUnitInterval(double value, bool expected)
    {
        Assert.Equal(expected, AnalysisRules.IsValidConfidence(value));
    }

    [Fact]
    public void Dedupe_TimestampIsTruncatedToMicroseconds()
    {
        var precise = new DateTimeOffset(2026, 12, 12, 14, 33, 0, TimeSpan.Zero).AddTicks(1234567);
        var truncated = AlertRules.TruncateToMicroseconds(precise);

        Assert.Equal(new DateTimeOffset(2026, 12, 12, 14, 33, 0, TimeSpan.Zero).AddTicks(1234560), truncated);
    }

    [Fact]
    public void EventEnvelope_UsesLowercaseEnums_UtcZTimestamps_AndOmitsNullAnalysis()
    {
        var incident = new Incident
        {
            Id = Guid.Parse("7c2f8e0a-4a52-4d0b-9f0e-3b6f1d9e2a44"),
            Number = 1,
            Status = IncidentStatus.Open,
            Title = "t",
            Team = "odeme",
            Services = ["odeme-api"],
            Severity = Severity.Critical,
            UpdatedAt = new DateTimeOffset(2026, 12, 12, 14, 33, 40, TimeSpan.FromHours(3)),
        };

        var (_, json) = StreamEnvelopeSerializer.Serialize(
            StreamSchemas.IncidentEvent, StreamSchemas.IncidentCreated,
            IncidentEventV1.From(incident), new DateTimeOffset(2026, 12, 12, 14, 33, 5, TimeSpan.Zero));

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("kentops.incident-event.v1", root.GetProperty("schema").GetString());
        Assert.Equal("2026-12-12T14:33:05.000Z", root.GetProperty("ts").GetString());
        var payload = root.GetProperty("payload");
        Assert.Equal("open", payload.GetProperty("status").GetString());
        Assert.Equal("critical", payload.GetProperty("severity").GetString());
        Assert.Equal("2026-12-12T11:33:40.000Z", payload.GetProperty("updatedAt").GetString());
        Assert.False(payload.TryGetProperty("analysis", out _));
    }

    [Fact]
    public void SnakeCase_IsAppliedToTableAndColumnNames()
    {
        Assert.Equal("starts_at", KentOpsDbContext.ToSnakeCase("StartsAt"));
        Assert.Equal("plain_summary_tr", KentOpsDbContext.ToSnakeCase("PlainSummaryTr"));
        Assert.Equal("status_code", KentOpsDbContext.ToSnakeCase("StatusCode"));
        Assert.Equal("id", KentOpsDbContext.ToSnakeCase("Id"));
    }

    [Fact]
    public void ConsumerParser_ExtractsDataFieldFromXReadGroupReply()
    {
        var fields = new RedisResult[] { RedisResult.Create((RedisValue)"data"), RedisResult.Create((RedisValue)"{\"schema\":\"kentops.incident-event.v1\"}") };
        var entry = RedisResult.Create(new RedisResult[] { RedisResult.Create((RedisValue)"1700000000-0"), RedisResult.Create(fields) });
        var entries = RedisResult.Create(new RedisResult[] { RedisResult.Create((RedisValue)"incidents.events"), RedisResult.Create(new[] { entry }) });
        var reply = RedisResult.Create(new[] { entries });

        var parsed = IncidentEventsConsumer.ParseEntries(reply).ToList();

        var single = Assert.Single(parsed);
        Assert.Equal("1700000000-0", single.Id);
        Assert.Equal("{\"schema\":\"kentops.incident-event.v1\"}", single.Data);
    }

    [Fact]
    public void ConsumerParser_TreatsNilReplyAsNoMessages()
    {
        Assert.Empty(IncidentEventsConsumer.ParseEntries(RedisResult.Create(RedisValue.Null)));
    }
}
