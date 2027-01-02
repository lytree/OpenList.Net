namespace OpenList.Media.Endpoints;

// No HttpContext/DbContext, provider instance, JWT or bearer token is retained.
// Only immutable selectors, hashed exact current proof and synthetic rows.
internal sealed record StandaloneProviderAdminSearchRow(Guid Handle, string SyntheticId, StandaloneProviderTextRow Row);
internal sealed record StandaloneProviderAdminSearchPlan(StandaloneProviderAdminScope Scope, string Source, long ActorId,
    string TokenDigest, string ActorDigest, string ScopeDigest, DateTimeOffset ExpiresAt, long Started,
    IReadOnlyList<StandaloneProviderAdminSearchRow> Rows);
internal sealed class StandaloneProviderAdminInteractionStore(TimeProvider clock)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private const int Capacity = 64;
    private readonly object sync = new();
    private readonly Dictionary<Guid, StandaloneProviderAdminSearchPlan> plans = [];
    internal bool Alive(StandaloneProviderAdminSearchPlan p) => clock.GetUtcNow() < p.ExpiresAt &&
        clock.GetTimestamp() >= p.Started && clock.GetElapsedTime(p.Started) < Lifetime;
    internal bool Add(Guid id, StandaloneProviderAdminSearchPlan p)
    {
        lock (sync)
        {
            foreach (var key in plans.Where(x => !Alive(x.Value)).Select(x => x.Key).ToArray()) plans.Remove(key);
            if (id == Guid.Empty || !Alive(p) || p.Rows.Count > 50 || plans.Count >= Capacity ||
                p.Rows.Any(x => x.Handle == Guid.Empty || x.SyntheticId != x.Row.Id) ||
                p.Rows.Select(x => x.Handle).Distinct().Count() != p.Rows.Count ||
                p.Rows.Select(x => x.SyntheticId).Distinct(StringComparer.Ordinal).Count() != p.Rows.Count) return false;
            return plans.TryAdd(id, p with { Rows = Array.AsReadOnly(p.Rows.ToArray()) });
        }
    }
    internal StandaloneProviderAdminSearchPlan? Take(Guid id, long actor, ContentPlaybackAuthProof auth)
    {
        lock (sync)
        {
            if (!plans.TryGetValue(id, out var plan)) return null;
            if (!Alive(plan)) { plans.Remove(id); return null; }
            // A different actor or session cannot burn an owner's handle.
            if (actor != plan.ActorId || auth.ActorDigest != plan.ActorDigest || auth.TokenDigest != plan.TokenDigest) return null;
            plans.Remove(id);
            return plan;
        }
    }
}
