using System.Security.Cryptography;
using System.Text.Json;
using OpenList.Media.Domain;
using OpenList.Media.Endpoints;

namespace OpenList.Tests;

public sealed class StandaloneProviderTextPipelineTests
{
    private sealed class SyntheticClock : TimeProvider
    {
        internal DateTimeOffset Now = new(2027, 1, 1, 1, 0, 0, TimeSpan.Zero);
        internal long Stamp;
        public override DateTimeOffset GetUtcNow() => Now;
        public override long GetTimestamp() => Stamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        internal void Advance(TimeSpan span) { Now += span; Stamp += span.Ticks; }
    }

    private sealed class SyntheticCapture(StandaloneProviderAuthorityStamp stamp) : IStandaloneProviderAuthorityCapture
    {
        internal StandaloneProviderAuthorityStamp? Current = stamp;
        internal int Captures;
        public Task<StandaloneProviderAuthorityStamp?> CaptureCurrentAsync(StandaloneProviderTextRequest request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Captures++;
            return Task.FromResult(Current);
        }
    }

    private sealed class SyntheticTextTransport : IStandaloneProviderTextTransport
    {
        internal int Searches, Details;
        internal Action? AfterSearch, AfterDetail;
        internal bool FailSearch;
        internal StandaloneProviderTextQuery? LastQuery;
        internal StandaloneProviderHostStamp? LastHost;
        internal IReadOnlyList<StandaloneProviderTextRow> Rows =
        [
            new("42", "Catalogue candidate", null, null, "Candidate overview"),
            new("43", "Other candidate", null, null, null)
        ];
        internal StandaloneProviderTextRow Row = new("42", "Catalogue candidate", "Candidate original", 2026, "Candidate overview");
        public Task<IReadOnlyList<StandaloneProviderTextRow>?> SearchAsync(StandaloneProviderHostStamp host,
            StandaloneProviderTextQuery query, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Searches++;
            LastHost = host;
            LastQuery = query;
            AfterSearch?.Invoke();
            if (FailSearch) throw new InvalidOperationException("Synthetic transport failure");
            return Task.FromResult<IReadOnlyList<StandaloneProviderTextRow>?>(Rows);
        }
        public Task<StandaloneProviderTextRow?> DetailAsync(StandaloneProviderHostStamp host,
            string selectedId, MediaLibraryType type, string language, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Details++;
            LastHost = host;
            AfterDetail?.Invoke();
            return Task.FromResult<StandaloneProviderTextRow?>(Row);
        }
    }

    private static string Digest<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
    private static StandaloneProviderAuthorityStamp Evidence(SyntheticClock clock)
    {
        var policy = new StandaloneProviderPolicySnapshot(7, "automatic", "[\"tmdb\"]", "zh-CN", 3);
        var owners = MediaFieldOwners.Serialize(new Dictionary<string, string>
        {
            ["title"]="manual", ["year"]="manual", ["original_title"]="manual"
        });
        var current = new StandaloneManualStamp(
            new(7, "Synthetic private library", MediaLibraryType.Movie, 1, "11111111111141118111111111111111", 2, clock.Now, 1),
            new(9, 7, 4, "Manual title", MediaLibraryType.Movie, null, 2024, null, clock.Now),
            owners, 2, 5, 3, Digest(policy.ToPolicy()), 3);
        return new(1, new(new string('A',64), new string('B',64), clock.Now.UtcDateTime.AddMinutes(-1), clock.Now.UtcDateTime.AddHours(1)),
            current, policy, new string('C',64), new string('D',64), new string('7',64), new string('E',64),
            new("tmdb", "official.legacy-scraper-tmdb", "standalone:22222222222242228222222222222222", "1.0.0", 8, new string('F',64)),
            new(true,true,true,true,true,true,true,true), Guid.Parse("33333333-3333-4333-8333-333333333333"));
    }

    private static readonly StandaloneProviderTextRequest Request = new(7,9,4,3,"tmdb");
    private static (SyntheticClock Clock, SyntheticCapture Capture, SyntheticTextTransport Transport, StandaloneProviderTextPipeline Pipeline) Setup(bool enabled = true)
    {
        var clock = new SyntheticClock();
        var capture = new SyntheticCapture(Evidence(clock));
        var transport = new SyntheticTextTransport();
        return (clock, capture, transport, new(new(enabled, enabled ? 1 : 0), capture, transport, clock));
    }

    [Test]
    public async Task Explicit_fake_search_preview_confirm_only_text_preserves_manual_clear_and_calls_once()
    {
        var (clock, capture, transport, pipeline) = Setup();
        var authority = capture.Current;
        await Assert.That(transport.Searches + transport.Details).IsEqualTo(0);
        var search = await pipeline.SearchAsync(Request);
        await Assert.That(search).IsNotNull();
        await Assert.That(transport.Searches).IsEqualTo(1);
        await Assert.That(transport.Details).IsEqualTo(0);
        await Assert.That(transport.LastQuery).IsEqualTo(new StandaloneProviderTextQuery("tmdb","Manual title",2024,MediaLibraryType.Movie,"zh-CN"));
        await Assert.That(transport.LastHost).IsEqualTo(authority!.Host);
        await Assert.That(search!.Fields.Candidates.Count).IsEqualTo(2);
        await Assert.That(await pipeline.PreviewAsync(search, "arbitrary-id")).IsNull();
        await Assert.That(transport.Details).IsEqualTo(0);
        var preview = await pipeline.PreviewAsync(search, "42");
        await Assert.That(preview).IsNotNull();
        await Assert.That(string.Join(",",preview!.Fields.AvailableFields)).IsEqualTo("overview");
        await Assert.That(string.Join(",",preview.Fields.ProtectedFields)).IsEqualTo("title,original_title,year");
        await Assert.That(await pipeline.ConfirmFieldsAsync(preview, ["original_title"])).IsNull();
        await Assert.That(await pipeline.ConfirmFieldsAsync(preview, ["overview","overview"])).IsNull();
        await Assert.That(transport.Details).IsEqualTo(1);
        var proposal = await pipeline.ConfirmFieldsAsync(preview, ["overview"]);
        await Assert.That(proposal).IsNotNull();
        await Assert.That(proposal!.Fields.Title).IsEqualTo("Manual title");
        await Assert.That(proposal.Fields.OriginalTitle).IsNull();
        await Assert.That(proposal.Fields.Year).IsEqualTo(2024);
        await Assert.That(proposal.Fields.Overview).IsEqualTo("Candidate overview");
        await Assert.That(string.Join(",", proposal.ChangedFields)).IsEqualTo("overview");
        await Assert.That(transport.Searches).IsEqualTo(1);
        await Assert.That(transport.Details).IsEqualTo(2);
        await Assert.That(await pipeline.ConfirmFieldsAsync(preview, ["overview"])).IsNull();
        await Assert.That(transport.Details).IsEqualTo(2);
        await Assert.That(capture.Current).IsEqualTo(authority);
        await Assert.That(capture.Current!.Current.Work.Overview).IsNull();
        await Assert.That(typeof(IStandaloneProviderTextTransport).GetMethods().Select(m => m.Name).Order().ToArray().SequenceEqual(
            new[] { "DetailAsync", "SearchAsync" })).IsTrue();
    }

    [Test]
    public async Task Closed_gate_and_invalid_admin_library_root_history_policy_host_deny_before_transport()
    {
        var (closedClock, closedCapture, closedTransport, closed) = Setup(false);
        await Assert.That(await closed.SearchAsync(Request)).IsNull();
        await Assert.That(closedCapture.Captures).IsEqualTo(0);
        await Assert.That(closedTransport.Searches + closedTransport.Details).IsEqualTo(0);

        var (clock, capture, transport, pipeline) = Setup();
        var good = capture.Current!;
        var bad = new[]
        {
            good with { ActorId=2 },
            good with { Auth=good.Auth with { TokenDigest="bad" } },
            good with { Auth=good.Auth with { ActorDigest="bad" } },
            good with { Auth=good.Auth with { ValidToUtc=clock.Now.UtcDateTime } },
            good with { Evidence=good.Evidence with { StandaloneGate=false } },
            good with { Evidence=good.Evidence with { PrimaryGate=false } },
            good with { Evidence=good.Evidence with { LocalAuthenticatedAdmin=false } },
            good with { Evidence=good.Evidence with { PrivateUnprotectedOwner=false } },
            good with { Evidence=good.Evidence with { ExactRootCurrent=false } },
            good with { Evidence=good.Evidence with { CreationAndFullHistoryVerified=false } },
            good with { Evidence=good.Evidence with { NoFileUnitSourceAsset=false } },
            good with { Evidence=good.Evidence with { ConfiguredTrustedOfficialHost=false } },
            good with { Current=good.Current with { Library=good.Current.Library with { CreatedBy=2 } } },
            good with { Current=good.Current with { Library=good.Current.Library with { Id=8 } } },
            good with { Current=good.Current with { Library=good.Current.Library with { RootIdentity="invalid" } } },
            good with { Current=good.Current with { Library=good.Current.Library with { ProfileRevision=0 } } },
            good with { Current=good.Current with { Work=good.Current.Work with { Revision=5 } } },
            good with { Current=good.Current with { Work=good.Current.Work with { ItemId=8 } } },
            good with { Current=good.Current with { OwnerRevision=0 } },
            good with { Current=good.Current with { MembershipRevision=0 } },
            good with { Current=good.Current with { HistoryRevision=-1 } },
            good with { Current=good.Current with { FieldOwnersJson="{\"title\":\"tmdb\"}" } },
            good with { Policy=good.Policy with { Revision=4 } },
            good with { Policy=good.Policy with { Language="en-US" } },
            good with { RootConfigurationDigest="invalid" },
            good with { RootRuntimeDigest="invalid" },
            good with { ProfileDigest="invalid" },
            good with { HistoryDigest="invalid" },
            good with { Host=good.Host with { ConfigurationRevision=0 } },
            good with { Host=good.Host with { ConfigurationDigest="invalid" } },
            good with { Host=good.Host with { Source="code" } },
            good with { Host=good.Host with { PluginId="untrusted.plugin" } },
            good with { Host=good.Host with { Version="0.1.0" } },
            good with { Host=good.Host with { InstanceId="primary:22222222222242228222222222222222" } }
        };
        foreach (var value in bad)
        {
            capture.Current=value;
            await Assert.That(await pipeline.SearchAsync(Request)).IsNull();
        }
        capture.Current=good;
        await Assert.That(await pipeline.SearchAsync(Request with { Source="untrusted" })).IsNull();
        await Assert.That(await pipeline.SearchAsync(Request with { ItemRevision=5 })).IsNull();
        await Assert.That(await pipeline.SearchAsync(Request with { PolicyRevision=4 })).IsNull();
        await Assert.That(transport.Searches+transport.Details).IsEqualTo(0);
    }

    [Test]
    public async Task Scope_mutation_before_preview_or_during_search_and_detail_cannot_revive_old_plan()
    {
        var (clock, capture, transport, pipeline) = Setup();
        var good=capture.Current!;
        transport.AfterSearch=()=>capture.Current=good with { Host=good.Host with { ConfigurationRevision=9 } };
        await Assert.That(await pipeline.SearchAsync(Request)).IsNull();
        await Assert.That(transport.Searches).IsEqualTo(1);
        await Assert.That(transport.Details).IsEqualTo(0);
        transport.AfterSearch=null;
        var mutations = new[]
        {
            good with { Auth=good.Auth with { TokenDigest=new string('1',64) } },
            good with { Auth=good.Auth with { ActorDigest=new string('2',64) } },
            good with { Current=good.Current with { Library=good.Current.Library with { RootVersion=3 } } },
            good with { Current=good.Current with { Library=good.Current.Library with { ProfileRevision=2 } } },
            good with { Current=good.Current with { OwnerRevision=3 } },
            good with { Current=good.Current with { MembershipRevision=6 } },
            good with { Current=good.Current with { HistoryRevision=4 } },
            good with { RootConfigurationDigest=new string('1',64) },
            good with { RootRuntimeDigest=new string('2',64) },
            good with { HistoryDigest=new string('3',64) },
            good with { Host=good.Host with { ConfigurationRevision=9 } },
            good with { Host=good.Host with { ConfigurationDigest=new string('4',64) } },
            good with { Host=good.Host with { InstanceId="standalone:33333333333343338333333333333333" } }
        };
        foreach(var changed in mutations)
        {
            capture.Current=good;
            var old=await pipeline.SearchAsync(Request);
            await Assert.That(old).IsNotNull();
            capture.Current=changed;
            await Assert.That(await pipeline.PreviewAsync(old!,"42")).IsNull();
            capture.Current=good;
            await Assert.That(await pipeline.PreviewAsync(old!,"42")).IsNull();
        }
        await Assert.That(transport.Details).IsEqualTo(0);
        var current=await pipeline.SearchAsync(Request);
        transport.AfterDetail=()=>capture.Current=good with { RootRuntimeDigest=new string('5',64) };
        await Assert.That(await pipeline.PreviewAsync(current!,"42")).IsNull();
        await Assert.That(transport.Details).IsEqualTo(1);
        capture.Current=good;
        transport.AfterDetail=null;
        await Assert.That(await pipeline.PreviewAsync(current!,"42")).IsNull();
        await Assert.That(transport.Details).IsEqualTo(1);
    }

    [Test]
    public async Task Changed_detail_or_foreign_plan_or_expired_scope_is_denied_without_retry()
    {
        var (clock,capture,transport,pipeline)=Setup();
        var search=await pipeline.SearchAsync(Request);
        var preview=await pipeline.PreviewAsync(search!,"42");
        var other=new StandaloneProviderTextPipeline(new(true,1),capture,transport,clock);
        await Assert.That(await other.PreviewAsync(search!,"42")).IsNull();
        await Assert.That(await other.ConfirmFieldsAsync(preview!,["overview"])).IsNull();
        await Assert.That(transport.Details).IsEqualTo(1);
        transport.Row=transport.Row with { Overview="Changed candidate" };
        await Assert.That(await pipeline.ConfirmFieldsAsync(preview!,["overview"])).IsNull();
        await Assert.That(transport.Details).IsEqualTo(2);
        await Assert.That(await pipeline.ConfirmFieldsAsync(preview!,["overview"])).IsNull();
        await Assert.That(transport.Details).IsEqualTo(2);
        var expiring=await pipeline.SearchAsync(Request);
        clock.Advance(TimeSpan.FromMinutes(5));
        await Assert.That(await pipeline.PreviewAsync(expiring!,"42")).IsNull();
        await Assert.That(transport.Details).IsEqualTo(2);
        transport.Rows=[new("https://fixture.invalid/id","Unsafe identity",null,null,null)];
        await Assert.That(await pipeline.SearchAsync(Request)).IsNull();
        await Assert.That(transport.Details).IsEqualTo(2);
        transport.FailSearch=true;
        var before=transport.Searches;
        await Assert.That(await pipeline.SearchAsync(Request)).IsNull();
        await Assert.That(transport.Searches).IsEqualTo(before+1);
    }

    [Test]
    public async Task Confirmation_recaptures_after_detail_and_monotonic_expiry_cannot_be_replayed()
    {
        var (clock,capture,transport,pipeline)=Setup();
        var good=capture.Current!;
        var search=await pipeline.SearchAsync(Request);
        var preview=await pipeline.PreviewAsync(search!,"42");
        await Assert.That(preview).IsNotNull();
        transport.AfterDetail=()=>capture.Current=good with { Host=good.Host with { ConfigurationDigest=new string('9',64) } };
        await Assert.That(await pipeline.ConfirmFieldsAsync(preview!,["overview"])).IsNull();
        await Assert.That(transport.Details).IsEqualTo(2);
        capture.Current=good;
        transport.AfterDetail=null;
        await Assert.That(await pipeline.ConfirmFieldsAsync(preview!,["overview"])).IsNull();
        await Assert.That(await pipeline.PreviewAsync(search!,"42")).IsNull();
        await Assert.That(transport.Details).IsEqualTo(2);

        var elapsed=await pipeline.SearchAsync(Request);
        // UTC may be shifted back; monotonic expiration alone must still close.
        clock.Stamp+=TimeSpan.FromMinutes(5).Ticks;
        await Assert.That(await pipeline.PreviewAsync(elapsed!,"42")).IsNull();
        await Assert.That(transport.Details).IsEqualTo(2);
        clock.Now+=TimeSpan.FromMinutes(1);
        var another=await pipeline.SearchAsync(Request);
        var otherPreview=await pipeline.PreviewAsync(another!,"42");
        capture.Current=good with { Current=good.Current with { MembershipRevision=6 } };
        await Assert.That(await pipeline.ConfirmFieldsAsync(otherPreview!,["overview"])).IsNull();
        await Assert.That(transport.Details).IsEqualTo(3);
        capture.Current=good;
        await Assert.That(await pipeline.ConfirmFieldsAsync(otherPreview!,["overview"])).IsNull();
        await Assert.That(transport.Details).IsEqualTo(3);
    }
}
