namespace Kentops.ModelGateway.Ollama;

/// <summary>Ollama failed and the call is not retried (maps to HTTP 502).</summary>
public sealed class OllamaUnavailableException(string message, Exception? inner = null)
    : Exception(message, inner);

/// <summary>Ollama timed out (maps to HTTP 504).</summary>
public sealed class OllamaTimeoutException()
    : Exception("Ollama did not answer within the configured timeout.");

/// <summary>Internal marker: a connection failure or 5xx that may be retried once.</summary>
internal sealed class OllamaTransientException(string message, Exception? inner = null)
    : Exception(message, inner);
