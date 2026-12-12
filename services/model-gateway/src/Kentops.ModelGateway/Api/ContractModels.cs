using System.Text.Json;

namespace Kentops.ModelGateway.Api;

// camelCase wire DTOs of contracts/model-gateway.openapi.yaml. Unknown request properties are ignored.

public sealed class ChatRequest
{
    public string? Agent { get; set; }
    public string? Task { get; set; }
    public string? IncidentId { get; set; }
    public List<ChatMessage>? Messages { get; set; }
    public int? MaxTokens { get; set; }
    public double? Temperature { get; set; }
    public string? Format { get; set; }
    public JsonElement? JsonSchema { get; set; }

    public Dictionary<string, string[]> Validate()
    {
        var errors = new Dictionary<string, string[]>();
        RequireText(errors, nameof(Agent), Agent);
        RequireText(errors, nameof(Task), Task);
        if (Messages is null || Messages.Count == 0)
        {
            errors[nameof(Messages)] = ["At least one message is required."];
        }
        else
        {
            for (var i = 0; i < Messages.Count; i++)
            {
                var m = Messages[i];
                if (m.Role is not ("system" or "user" or "assistant"))
                {
                    errors[$"{nameof(Messages)}[{i}].role"] = ["Role must be system, user or assistant."];
                }
                if (m.Content is null)
                {
                    errors[$"{nameof(Messages)}[{i}].content"] = ["Content is required."];
                }
            }
        }
        if (MaxTokens is < 1)
        {
            errors[nameof(MaxTokens)] = ["maxTokens must be at least 1."];
        }
        if (Temperature is < 0 or > 2)
        {
            errors[nameof(Temperature)] = ["temperature must be between 0 and 2."];
        }
        if (Format is not null && Format != "json")
        {
            errors[nameof(Format)] = ["format must be \"json\" when set."];
        }
        if (JsonSchema is { } schema && schema.ValueKind != JsonValueKind.Object)
        {
            errors[nameof(JsonSchema)] = ["jsonSchema must be a JSON object."];
        }
        return errors;
    }

    private static void RequireText(Dictionary<string, string[]> errors, string field, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors[field] = [$"{field} is required."];
        }
    }
}

public sealed class ChatMessage
{
    public string? Role { get; set; }
    public string? Content { get; set; }
}

public sealed class ChatResponse
{
    public required string Text { get; init; }
    public required string Model { get; init; }
    public required int PromptTokens { get; init; }
    public required int CompletionTokens { get; init; }
    public required long LatencyMs { get; init; }
    public required long GpuMs { get; init; }
    public required MaskedInfo Masked { get; init; }
}

public sealed class MaskedInfo
{
    public required int Count { get; init; }
    public required string[] Kinds { get; init; }
}

public sealed class EmbedRequest
{
    public string? Agent { get; set; }
    public List<string>? Texts { get; set; }

    public Dictionary<string, string[]> Validate()
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(Agent))
        {
            errors[nameof(Agent)] = ["Agent is required."];
        }
        if (Texts is null || Texts.Count == 0)
        {
            errors[nameof(Texts)] = ["At least one text is required."];
        }
        else if (Texts.Any(t => t is null))
        {
            errors[nameof(Texts)] = ["Texts must not contain null."];
        }
        return errors;
    }
}

public sealed class EmbedResponse
{
    public required string Model { get; init; }
    public required int Dim { get; init; }
    public required float[][] Vectors { get; init; }
}
