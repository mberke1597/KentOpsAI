using System.Text.Json;
using Xunit;

namespace Kentops.Bff.Tests.Support;

/// <summary>Assertions shared by the endpoint tests: envelope and payload checked against contracts/schemas.</summary>
public static class IncidentEvents
{
    /// <summary>
    /// Validates an incidents.events message (envelope and incident-event.v1 payload) against the schemas, checks the
    /// envelope type and returns the payload.
    /// </summary>
    public static JsonElement AssertValid(PublishedMessage message, string expectedType)
    {
        var envelope = message.Root;
        Assert.Equal("incidents.events", message.Stream);
        Assert.Null(ContractFiles.ValidationError("streams-envelope.json", envelope));
        Assert.Equal("kentops.incident-event.v1", envelope.GetProperty("schema").GetString());
        Assert.Equal(expectedType, envelope.GetProperty("type").GetString());
        var payload = envelope.GetProperty("payload");
        Assert.Null(ContractFiles.ValidationError("incident-event.v1.json", payload));
        return payload;
    }
}
