using OpenList.Media.Services;

namespace OpenList.Media.Endpoints;

// Comparison digests only; no scoped objects, connection strings, credentials,
// raw bearer tokens or actual provider instances. Current authority must be
// independently recaptured by the future isolated bridge before using these.
internal sealed record StandaloneProviderAdminReviewSession(long ActorId, string ActorDigest, string TokenDigest,
    string StoreDigest, Guid RestoreGeneration);
internal sealed record StandaloneProviderAdminReviewIdentity(StandaloneProviderAdminReviewSession Session,
    string AuthorityDigest, string HostConfigurationDigest);
internal sealed record StandaloneProviderAdminReviewSeed(StandaloneProviderAdminScope Scope, string Source,
    Guid SearchId, Guid CandidateId, StandaloneProviderAdminReviewIdentity Identity, DateTimeOffset ExpiresAt, long Started,
    IReadOnlyList<StandaloneProviderAdminSearchRow> Rows, StandaloneProviderTextRow Detail,
    StandaloneProviderAdminValues Current, StandaloneProviderAdminValues Proposed,
    IReadOnlyList<string> Available, IReadOnlyList<string> Protected);

internal sealed class StandaloneProviderAdminReviewStore(StandaloneProviderAdminConfirmRuntime runtime, TimeProvider clock)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private const int Limit = 64;
    private readonly object sync = new();
    private readonly object issuer = new();
    private readonly Dictionary<Guid, Entry> entries = [];
    private sealed record Entry(StandaloneProviderAdminReviewSeed Seed, ReadbackExpectation? Readback);
    // Never exposed through JSON; selection and expected values remain bounded.
    internal sealed record ReadbackExpectation(StandaloneProviderAdminConfirmCommand Command,
        StandaloneProviderAdminReviewIdentity Identity, StandaloneProviderAdminValues Expected,
        DateTimeOffset ExpiresAt, long Started);
    // The server-generated operation is the final first A2 durable OperationId.
    // The private issuer marker cannot be created by an HTTP caller. Even an
    // in-process fabricated Claim cannot be adopted by a different store.
    internal sealed class Claim(object marker, StandaloneProviderAdminReviewSeed seed,
        StandaloneProviderAdminConfirmCommand command)
    {
        private int adopted;
        internal Guid OperationId => command.OperationId;
        internal Guid RequestId => command.RequestId;
        internal bool Take(object key) => ReferenceEquals(marker,key) && Interlocked.Exchange(ref adopted,1)==0;
        internal StandaloneProviderAdminReviewSeed Seed { get; } = seed;
        internal StandaloneProviderAdminConfirmCommand Command { get; } = command;
    }
    private bool Enabled => runtime.IsolatedEnabled && runtime.AdminUserId > 0;
    private bool Alive(DateTimeOffset expires,long start)
    {
        var now = clock.GetUtcNow();
        return expires.Offset == TimeSpan.Zero && expires > now && expires <= now.Add(Lifetime) &&
            clock.GetTimestamp() >= start && clock.GetElapsedTime(start) < Lifetime;
    }
    private static bool Digest(string? v) => v is { Length: 64 } && v.All(c=>c is >= '0' and <= '9' or >= 'A' and <= 'F');
    private bool Session(StandaloneProviderAdminReviewSession? s) => Enabled && s != null && s.ActorId == runtime.AdminUserId &&
        Digest(s.ActorDigest) && Digest(s.TokenDigest) && Digest(s.StoreDigest) && s.RestoreGeneration != Guid.Empty;
    private bool Identity(StandaloneProviderAdminReviewIdentity? i) => i != null && Session(i.Session) &&
        Digest(i.AuthorityDigest) && Digest(i.HostConfigurationDigest);
    private static bool Owner(StandaloneProviderAdminReviewSession a,StandaloneProviderAdminReviewSession b) =>
        a.ActorId == b.ActorId && a.ActorDigest == b.ActorDigest && a.TokenDigest == b.TokenDigest;
    private static bool Row(string source,StandaloneProviderTextRow? row) => row != null &&
        StandaloneOfficialTextSdkBoundary.AllowedId(source,row.Id) &&
        StandaloneProviderAdminInteractionContracts.Safe(new(row.Title,row.OriginalTitle,row.Year,row.Overview));
    private static object? Value(StandaloneProviderAdminValues v,string field) => field switch
    { "title"=>v.Title,"original_title"=>v.OriginalTitle,"year"=>v.Year,"overview"=>v.Overview,_=>null };
    private static readonly IReadOnlyList<string> AllFields=Array.AsReadOnly(new[]{"title","original_title","year","overview"});
    private bool ValidSeed(StandaloneProviderAdminReviewSeed? s)
    {
        if (s == null || !StandaloneProviderAdminConfirmContracts.Scope(s.Scope) ||
            !StandaloneProviderAdminInteractionContracts.Source(s.Source) || !Identity(s.Identity) ||
            s.SearchId == Guid.Empty || s.CandidateId == Guid.Empty || s.SearchId == s.CandidateId ||
            !Alive(s.ExpiresAt,s.Started) || s.Rows is not { Count:>=1 and <=50 } ||
            s.Rows.Any(x=>x == null || x.Handle == Guid.Empty || x.SyntheticId != x.Row?.Id || !Row(s.Source,x.Row)) ||
            s.Rows.Select(x=>x.Handle).Distinct().Count()!=s.Rows.Count ||
            s.Rows.Select(x=>x.SyntheticId).Distinct(StringComparer.Ordinal).Count()!=s.Rows.Count ||
            !Row(s.Source,s.Detail) || s.Rows.Count(x=>x.Handle==s.CandidateId && x.SyntheticId==s.Detail.Id)!=1 ||
            s.Current == null || s.Proposed == null || !StandaloneProviderAdminInteractionContracts.Safe(s.Current) || !StandaloneProviderAdminInteractionContracts.Safe(s.Proposed) ||
            !StandaloneProviderAdminConfirmContracts.OrderedFields(s.Available) ||
            s.Protected is not { Count: >= 1 and <=4 } || !s.Protected.Contains("title") ||
            !s.Protected.SequenceEqual(AllFields.Where(s.Protected.Contains),StringComparer.Ordinal) ||
            s.Available.Any(s.Protected.Contains)) return false;
        var detail = new StandaloneProviderAdminValues(s.Detail.Title,s.Detail.OriginalTitle,s.Detail.Year,s.Detail.Overview);
        return AllFields.All(f=>s.Available.Contains(f) ?
            Value(s.Current,f)==null && Value(s.Proposed,f)!=null && Equals(Value(s.Proposed,f),Value(detail,f)) :
            Equals(Value(s.Proposed,f),Value(s.Current,f)));
    }
    private void Prune()
    {
        foreach(var id in entries.Where(x=>!Alive(x.Value.Seed.ExpiresAt,x.Value.Seed.Started)).Select(x=>x.Key).ToArray())
            entries.Remove(id);
    }
    internal Guid? Issue(StandaloneProviderAdminReviewSeed seed)
    {
        lock(sync)
        {
            Prune(); if(!ValidSeed(seed) || entries.Count>=Limit) return null;
            var frozen=seed with {Rows=Array.AsReadOnly(seed.Rows.ToArray()),Available=Array.AsReadOnly(seed.Available.ToArray()),
                Protected=Array.AsReadOnly(seed.Protected.ToArray())};
            var operation=Guid.NewGuid();
            if(operation==frozen.SearchId || operation==frozen.CandidateId || !entries.TryAdd(operation,new(frozen,null))) return null;
            return operation;
        }
    }
    // A current exact authenticated owner consumes once. A foreign caller
    // cannot burn the plan; an owner selecting a stale/invalid review can never
    // revive it. No transport or persistence occurs here.
    internal Claim? Take(StandaloneProviderAdminConfirmCommand command,StandaloneProviderAdminReviewIdentity current)
    {
        lock(sync)
        {
            if(!Enabled || !entries.TryGetValue(command.OperationId,out var entry)) return null;
            var s=entry.Seed;
            if(!Alive(s.ExpiresAt,s.Started)){entries.Remove(command.OperationId);return null;}
            if(current?.Session == null || !Owner(s.Identity.Session,current.Session) || entry.Readback!=null) return null;
            if(!Identity(current) || !StandaloneProviderAdminConfirmContracts.Valid(command) || s.Identity!=current || command.Scope!=s.Scope ||
                command.Source!=s.Source || command.RequestId==s.SearchId || command.RequestId==s.CandidateId ||
                !command.SelectedFields.All(s.Available.Contains))
            {entries.Remove(command.OperationId);return null;}
            var frozen=command with {SelectedFields=Array.AsReadOnly(command.SelectedFields.ToArray())};
            var expected=s.Current with {
                OriginalTitle=frozen.SelectedFields.Contains("original_title")?s.Proposed.OriginalTitle:s.Current.OriginalTitle,
                Year=frozen.SelectedFields.Contains("year")?s.Proposed.Year:s.Current.Year,
                Overview=frozen.SelectedFields.Contains("overview")?s.Proposed.Overview:s.Current.Overview};
            entries[command.OperationId]=entry with {Readback=new(frozen,current,expected,s.ExpiresAt,s.Started)};
            return new(issuer,s,frozen);
        }
    }
    // The future first A2 adoption uses only this exact private claim. It still
    // must recapture actual authority and reproject candidate/selection.
    internal bool TakeForAdoption(Claim claim)
    {
        lock(sync)
        {
            Prune();
            return Enabled && entries.TryGetValue(claim.OperationId,out var e) && e.Readback is {} read &&
                ReferenceEquals(e.Seed,claim.Seed) && ReferenceEquals(read.Command,claim.Command) &&
                Alive(e.Seed.ExpiresAt,e.Seed.Started) && claim.Take(issuer);
        }
    }
    // GET-only expectation lookup, not an outcome and never an authority.
    // Current pre-write authority digest may legitimately change after apply,
    // so only the bound actor/session/store/restore identity is compared here;
    // the future durable verifier must independently verify live post-state.
    internal ReadbackExpectation? FindExpectation(StandaloneProviderAdminConfirmCommand command,StandaloneProviderAdminReviewSession current)
    {
        lock(sync)
        {
            Prune();
            if(!Session(current) || !StandaloneProviderAdminConfirmContracts.Valid(command) ||
                !entries.TryGetValue(command.OperationId,out var entry) || entry.Readback is not {} read ||
                !Alive(read.ExpiresAt,read.Started) || read.Identity.Session!=current ||
                !StandaloneProviderAdminConfirmContracts.Same(read.Command,command))return null;
            return read;
        }
    }
}
