using Kentops.Bff.Domain.Knowledge;

namespace Kentops.Bff.Services;

/// <summary>
/// Embeds texts through the gateway and checks the dimension before anything is stored or searched: Embedding:Dim, the
/// column of knowledge_chunks and every returned vector must agree, otherwise the call fails with a clear message.
/// </summary>
public sealed class VerifiedEmbedder(IEmbeddingClient client, IKnowledgeStore store, EmbeddingOptions options)
{
    public async Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken)
    {
        var configured = EmbeddingDimensions.Require(options);
        var columnDimension = await store.GetVectorDimensionAsync(cancellationToken);
        var batch = await client.EmbedAsync(texts, cancellationToken);
        try
        {
            EmbeddingDimensions.Verify(configured, columnDimension, batch);
        }
        catch (KnowledgeDimensionMismatchException ex)
        {
            throw ApiException.Unprocessable("Embedding dimension mismatch", ex.Message);
        }
        return batch.Vectors;
    }
}
