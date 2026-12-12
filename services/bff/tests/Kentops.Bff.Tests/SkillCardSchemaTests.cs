using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using Kentops.Bff.Domain.Knowledge;
using Kentops.Bff.Tests.Support;
using Xunit;

namespace Kentops.Bff.Tests;

/// <summary>
/// The BFF validates skill cards with SkillCardRules (no schema library at runtime). These tests hold that mirror to
/// contracts/skill-card.schema.json: the same verdict on the examples and on a set of broken cards.
/// Format-only rules (uuid, date-time) are not asserted by JsonSchema.Net by default, so they are checked on the BFF side only.
/// </summary>
public sealed class SkillCardSchemaTests
{
    private static readonly JsonSchema Schema = JsonSchema.FromText(File.ReadAllText(ContractFiles.Path("contracts", "skill-card.schema.json")));

    private static JsonNode Example(string name) =>
        JsonNode.Parse(File.ReadAllText(ContractFiles.Path("contracts", "examples", "skill-card", name)))!;

    private static bool SchemaAccepts(JsonNode node)
    {
        var element = JsonSerializer.SerializeToElement(node);
        return Schema.Evaluate(element).IsValid;
    }

    [Theory]
    [InlineData("approved.json")]
    [InlineData("draft.json")]
    public void Examples_AreValidForBothTheSchemaAndTheBffRules(string file)
    {
        var card = Example(file);

        Assert.True(SchemaAccepts(card));
        Assert.Empty(SkillCardRules.Validate(card));
    }

    public static IEnumerable<object[]> BrokenCards()
    {
        yield return ["missing-required", "missing required field"];
        yield return ["unknown-root", "unknown root property"];
        yield return ["bad-id", "id pattern"];
        yield return ["version-zero", "version below minimum"];
        yield return ["bad-service-type", "serviceType enum"];
        yield return ["bad-fix-kind", "fixKind enum"];
        yield return ["bad-status", "status enum"];
        yield return ["empty-fix-steps", "fixSteps minItems"];
        yield return ["empty-title", "empty title"];
        yield return ["symptoms-not-array", "symptoms type"];
        yield return ["unknown-signature", "unknown signature property"];
        yield return ["bad-metric", "metric direction"];
        yield return ["bad-signature-service-type", "signature serviceTypes enum"];
        yield return ["verification-not-strings", "verification items"];
    }

    private static void Break(string key, JsonObject c)
    {
        switch (key)
        {
            case "missing-required": c.Remove("rootCause"); break;
            case "unknown-root": c["unknown"] = "x"; break;
            case "bad-id": c["id"] = "Bad_ID"; break;
            case "version-zero": c["version"] = 0; break;
            case "bad-service-type": c["serviceType"] = "mainframe"; break;
            case "bad-fix-kind": c["fixKind"] = "reboot"; break;
            case "bad-status": c["status"] = "bogus"; break;
            case "empty-fix-steps": c["fixSteps"] = new JsonArray(); break;
            case "empty-title": c["title"] = ""; break;
            case "symptoms-not-array": c["signature"]!["symptoms"] = "tek metin"; break;
            case "unknown-signature": c["signature"]!["extra"] = 1; break;
            case "bad-metric":
                c["signature"]!["metrics"] = new JsonArray(new JsonObject { ["name"] = "db_pool", ["direction"] = "sideways" });
                break;
            case "bad-signature-service-type": c["signature"]!["serviceTypes"] = new JsonArray(JsonValue.Create("mainframe")); break;
            case "verification-not-strings": c["verification"] = new JsonArray(JsonValue.Create(1)); break;
            default: throw new ArgumentOutOfRangeException(nameof(key), key);
        }
    }

    [Theory]
    [MemberData(nameof(BrokenCards))]
    public void BrokenCards_AreRejectedByBothTheSchemaAndTheBffRules(string key, string why)
    {
        var card = Example("draft.json").AsObject();
        Break(key, card);

        Assert.False(SchemaAccepts(card), $"schema should reject: {why}");
        Assert.NotEmpty(SkillCardRules.Validate(card));
    }

    [Fact]
    public void FormatRules_AreCheckedByTheBff()
    {
        var card = Example("approved.json").AsObject();
        card["sourceIncidentId"] = "not-a-guid";
        Assert.Contains(SkillCardRules.Validate(card), e => e.Field == "sourceIncidentId");

        card = Example("approved.json").AsObject();
        card["approvedAt"] = "yesterday";
        Assert.Contains(SkillCardRules.Validate(card), e => e.Field == "approvedAt");
    }

    [Fact]
    public void EmbeddingText_MatchesTheContractExample()
    {
        var approved = Example("approved.json").AsObject();

        var text = SkillCardRules.BuildEmbeddingText(approved);

        Assert.Equal(approved["embeddingText"]!.GetValue<string>(), text);
    }
}
