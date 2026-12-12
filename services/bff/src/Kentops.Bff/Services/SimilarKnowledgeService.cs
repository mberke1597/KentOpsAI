using Kentops.Bff.Domain.Knowledge;

namespace Kentops.Bff.Services;

/// <summary>
/// Similarity search over approved knowledge (runbooks, alert rules, postmortems and approved skill cards). Used by the
/// suggestion and agent side; there is no HTTP endpoint for it in the contracts yet. Results come only from the store,
/// which reads v_approved_knowledge.
/// </summary>
public sealed class SimilarKnowledgeService(VerifiedEmbedder embedder, IKnowledgeStore store)
{
    public async Task<IReadOnlyList<KnowledgeHit>> FindAsync(string queryText, KnowledgeSearchFilter filter, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(queryText))
        {
            return [];
        }

        var vectors = await embedder.EmbedAsync([queryText.Trim()], cancellationToken);
        return await store.SearchAsync(vectors[0], filter, cancellationToken);
    }
}
