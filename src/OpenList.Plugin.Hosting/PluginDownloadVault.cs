using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Download;

namespace OpenList.Plugin.Hosting;

/// <summary>Application-authorized stable request binding. Raw sources are never in task payloads or receipts.</summary>
public sealed record PluginDownloadBinding(string OperationId,long OwnerId,string ProviderId,string PluginId,string Version,
    string InstanceId,long ConfigurationRevision,string SourceDigest);
public sealed record PluginDownloadCandidate(DownloadArtifact Artifact,bool Verified);
public sealed record PluginDownloadCandidateReceipt(string TaskId,PluginDownloadBinding Binding,IReadOnlyList<PluginDownloadCandidate> Candidates);
/// <summary>Minimal durable evidence that the task owner reviewed one subscriber and a verified completion.</summary>
public sealed record PluginBusinessDispatchReview(string TaskId,string CompletionId,string CandidateDigest,int Count,
    DateTimeOffset OccurredAt,PluginDispatchBinding Target,string? RetryPolicyEpoch=null);

/// <summary>Immutable automatic-retry permission, issued only by a live manual confirmation after a known failed first attempt.</summary>
public sealed record PluginBusinessRetryGrant(PluginBusinessDispatchReview Review,string PolicyEpoch,string OwnerStamp,string LifecycleDigest,
    DateTimeOffset CreatedAt,DateTimeOffset ExpiresAt);
/// <summary>Encrypted source snapshots and immutable candidate manifests, independent from the canonical media/VFS store.</summary>
public sealed class PluginDownloadVault(PluginHostOptions options)
{
    private sealed record SourceRecord(PluginDownloadBinding Binding,DownloadSubmitRequest Request);
    private readonly string _root=Path.GetFullPath(Path.Combine(options.DataDirectory,"download-candidates"));
    private readonly PluginSettingsProtection _protection=new(options);
    private static string Sha(string source)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
    public static string SourceDigest(string source)=>Sha(source);
    private static bool SafeDigest(string? value)=>value is {Length:64}&&value.All(char.IsAsciiHexDigit);
    private static void Validate(PluginDownloadBinding binding)
    {
        if(!SafeDigest(binding.OperationId)||!SafeDigest(binding.SourceDigest)||binding.OwnerId<=0||
            !ExtraPluginProvider.Token(binding.ProviderId)||!PluginManifestValidator.IsValidPluginId(binding.PluginId)||
            !PluginSemVer.TryParse(binding.Version,out _)||!ExtraPluginProvider.Token(binding.InstanceId)||binding.ConfigurationRevision<0)
            throw PluginErrors.InvalidRequest("Invalid download authorization binding.");
    }
    private static bool Link(string path)
    {try{return(File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0;}catch(FileNotFoundException){return false;}catch(DirectoryNotFoundException){return false;}}
    private FileStream Lock()
    {
        Directory.CreateDirectory(_root);
        if(Link(_root))throw PluginErrors.Unavailable("Download evidence path is not trusted.");
        var path=Path.Combine(_root,"vault.lock");
        for(var i=0;i<100;i++)
        {
            try
            {
                if(Link(path))throw PluginErrors.Unavailable("Download evidence lock is not trusted.");
                return new FileStream(path,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            }
            catch(IOException)when(i<99){Thread.Sleep(20);}
            catch(IOException){break;}
            catch(UnauthorizedAccessException){break;}
        }
        throw PluginErrors.Unavailable("Download evidence is unavailable.");
    }
    private string SourcePath(PluginDownloadBinding b)=>Path.Combine(_root,b.OperationId+".source.json");
    private string CandidatePath(PluginDownloadBinding b)=>Path.Combine(_root,b.OperationId+".candidate.json");
    private static string Scope(PluginDownloadBinding b)=>"download-source:"+b.OperationId+":"+b.OwnerId;
    private static string ReadSafe(string path,long max)
    {
        if(Link(path)||new FileInfo(path).Length>max)throw PluginErrors.Unavailable("Download evidence is invalid.");
        return File.ReadAllText(path);
    }
    private static void WriteAtomic(string path,byte[] bytes)
    {
        var temp=path+".tmp-"+Guid.NewGuid().ToString("N");
        try
        {
            using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None,8192,FileOptions.WriteThrough))
            {output.Write(bytes);output.Flush(true);}
            File.Move(temp,path,false);
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
    }
    public void StoreSource(PluginDownloadBinding binding,DownloadSubmitRequest request)
    {
        Validate(binding);
        ExtraPluginProvider.Require(PluginDownloadProvider.ValidSubmit(request)&&request.OperationId==binding.OperationId&&Sha(request.Source)==binding.SourceDigest,
            "Download source does not match authorization.");
        using var gate=Lock();
        var path=SourcePath(binding);
        if(File.Exists(path))
        {
            if(ReadSourceUnlocked(binding)!=request)throw PluginErrors.Conflict("Download source authorization changed.");
            return;
        }
        var encrypted=_protection.Encrypt(JsonSerializer.SerializeToUtf8Bytes(new SourceRecord(binding,request)),Scope(binding));
        WriteAtomic(path,Encoding.UTF8.GetBytes(encrypted));
    }
    public DownloadSubmitRequest ReadSource(PluginDownloadBinding binding)
    {Validate(binding);using var gate=Lock();return ReadSourceUnlocked(binding);}
    private DownloadSubmitRequest ReadSourceUnlocked(PluginDownloadBinding binding)
    {
        byte[]? clear=null;
        try
        {
            clear=_protection.Decrypt(ReadSafe(SourcePath(binding),128*1024),Scope(binding));
            var record=JsonSerializer.Deserialize<SourceRecord>(clear);
            if(record is null||record.Binding!=binding||record.Request is null||record.Request.OperationId!=binding.OperationId||
                Sha(record.Request.Source)!=binding.SourceDigest||!PluginDownloadProvider.ValidSubmit(record.Request))
                throw PluginErrors.Conflict("Download authorization changed.");
            return record.Request;
        }
        catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException or FormatException)
        {throw PluginErrors.Unavailable("Encrypted download authorization is unavailable.");}
        finally{if(clear is not null)CryptographicOperations.ZeroMemory(clear);}
    }
    public PluginDownloadCandidateReceipt? ReadCandidate(PluginDownloadBinding binding)
    {Validate(binding);using var gate=Lock();return ReadCandidateUnlocked(binding);}
    private PluginDownloadCandidateReceipt? ReadCandidateUnlocked(PluginDownloadBinding binding)
    {
        var path=CandidatePath(binding);
        if(!File.Exists(path))return null;
        try
        {
            var candidate=JsonSerializer.Deserialize<PluginDownloadCandidateReceipt>(ReadSafe(path,1024*1024));
            if(candidate is null||candidate.Binding!=binding||!ExtraPluginProvider.Token(candidate.TaskId)||candidate.Candidates is null||
                candidate.Candidates.Count is <1 or >100||candidate.Candidates.Any(c=>c is null||c.Artifact is null))
                throw PluginErrors.Conflict("Download candidate receipt changed.");
            return candidate;
        }
        catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or JsonException)
        {throw PluginErrors.Unavailable("Download candidate receipt unavailable.");}
    }
    public static string CandidateDigest(PluginDownloadCandidateReceipt receipt)=>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(receipt)));
    private string ReviewedPath(PluginDownloadBinding binding,string kind)
    {
        if(kind is not ("notification" or "event"))throw PluginErrors.InvalidRequest("Unknown business capability.");
        return Path.Combine(_root,binding.OperationId+".review-"+kind+".json");
    }
    private PluginBusinessDispatchReview? ReadReviewUnlocked(PluginDownloadBinding binding,string kind)
    {
        var path=ReviewedPath(binding,kind);
        if(!File.Exists(path))return null;
        try{var review=JsonSerializer.Deserialize<PluginBusinessDispatchReview>(ReadSafe(path,32*1024));
            if(review is null||review.Target is null||review.Target.Kind!=kind||!SafeDigest(review.CompletionId)||
               !SafeDigest(review.CandidateDigest)||!ExtraPluginProvider.Token(review.TaskId)||review.Count is <1 or >100||
               !ExtraPluginProvider.Token(review.Target.ProviderId)||!PluginManifestValidator.IsValidPluginId(review.Target.PluginId)||
               !PluginSemVer.TryParse(review.Target.Version,out _)||!ExtraPluginProvider.Token(review.Target.InstanceId)||review.Target.ConfigurationRevision<0||review.RetryPolicyEpoch is not null&&(!Guid.TryParseExact(review.RetryPolicyEpoch,"N",out var retryEpoch)||retryEpoch==Guid.Empty))
                throw PluginErrors.Conflict("Business review evidence changed.");
            return review;}
        catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or JsonException)
        {throw PluginErrors.Unavailable("Business review evidence unavailable.");}
    }
    public PluginBusinessDispatchReview? ReadBusinessReview(PluginDownloadBinding binding,string kind)
    {Validate(binding);using var gate=Lock();return ReadReviewUnlocked(binding,kind);}
    public bool RecordBusinessReview(PluginDownloadBinding binding,PluginBusinessDispatchReview review)
    {
        Validate(binding);
        using var gate=Lock();
        var receipt=ReadCandidateUnlocked(binding)??throw PluginErrors.Conflict("Verified candidates are missing.");
        if(receipt.TaskId!=review.TaskId||receipt.Candidates.Count!=review.Count||receipt.Candidates.Any(c=>!c.Verified||!SafeDigest(c.Artifact.Sha256))||
           CandidateDigest(receipt)!=review.CandidateDigest||!SafeDigest(review.CompletionId)||review.Target is null)
            throw PluginErrors.Conflict("Download business evidence changed.");
        var existing=ReadReviewUnlocked(binding,review.Target.Kind);
        if(existing is not null){if(existing!=review)throw PluginErrors.Conflict("Original business review cannot be replaced.");return false;}
        WriteAtomic(ReviewedPath(binding,review.Target.Kind),JsonSerializer.SerializeToUtf8Bytes(review));
        return true;
    }
    private string RetryPath(PluginDownloadBinding binding,string kind)=>ReviewedPath(binding,kind)+".retry";
    private PluginBusinessRetryGrant? ReadRetryUnlocked(PluginDownloadBinding binding,string kind)
    {
        var path=RetryPath(binding,kind);
        if(!File.Exists(path))return null;
        var result=JsonSerializer.Deserialize<PluginBusinessRetryGrant>(ReadSafe(path,64*1024));
        if(result is null||result.Review is null||result.Review.RetryPolicyEpoch!=result.PolicyEpoch||result.Review.Target?.Kind!=kind||!Guid.TryParseExact(result.PolicyEpoch,"N",out var epoch)||epoch==Guid.Empty||
            !SafeDigest(result.OwnerStamp)||!SafeDigest(result.LifecycleDigest)||result.ExpiresAt<=result.CreatedAt||
            result.ExpiresAt-result.CreatedAt>TimeSpan.FromMinutes(15)||ReadReviewUnlocked(binding,kind)!=result.Review)
            throw PluginErrors.Conflict("Retry grant is not the immutable original review.");
        return result;
    }
    public PluginBusinessRetryGrant? ReadRetryGrant(PluginDownloadBinding binding,string kind)
    {
        Validate(binding);using var gate=Lock();
        if(File.Exists(RetryPath(binding,kind)+".revoked"))return null;
        return ReadRetryUnlocked(binding,kind);
    }
    public void GrantRetry(PluginDownloadBinding binding,PluginBusinessRetryGrant grant)
    {
        Validate(binding);using var gate=Lock();var kind=grant.Review.Target.Kind;
        if(File.Exists(RetryPath(binding,kind)+".revoked"))return;
        var original=ReadRetryUnlocked(binding,kind);
        if(original is not null)return; // Never renew, even with fresh confirmation or a longer deadline.
        if(ReadReviewUnlocked(binding,kind)!=grant.Review||grant.Review.RetryPolicyEpoch!=grant.PolicyEpoch||!Guid.TryParseExact(grant.PolicyEpoch,"N",out var epoch)||epoch==Guid.Empty||
            !SafeDigest(grant.OwnerStamp)||!SafeDigest(grant.LifecycleDigest)||grant.ExpiresAt<=grant.CreatedAt||grant.ExpiresAt-grant.CreatedAt>TimeSpan.FromMinutes(15))
            throw PluginErrors.Conflict("Retry authorization does not match a manual review.");
        WriteAtomic(RetryPath(binding,kind),JsonSerializer.SerializeToUtf8Bytes(grant));
    }
    public void RevokeRetry(PluginDownloadBinding binding,string kind)
    {
        Validate(binding);using var gate=Lock();var path=RetryPath(binding,kind)+".revoked";
        if(!File.Exists(path)&&ReadRetryUnlocked(binding,kind) is not null)WriteAtomic(path,"revoked-v1"u8.ToArray());
    }
    public async Task StageArtifactAsync(PluginDownloadBinding binding, DownloadArtifact artifact, Stream source, CancellationToken ct)
    {
        Validate(binding);
        if (!SafeDigest(artifact.Sha256) || artifact.Size < 0 || artifact.Size > 2L * 1024 * 1024 * 1024 ||
            !PluginPackageInspector.TryNormalizeEntryName(artifact.RelativePath,false,out var normalized) || normalized != artifact.RelativePath)
            throw PluginErrors.InvalidRequest("Staged artifact exceeds safe host transfer limits.");
        string path;
        using (Lock())
        {
            var dir=Path.Combine(_root,"staging",binding.OperationId);
            Directory.CreateDirectory(dir);
            if(Link(Path.Combine(_root,"staging"))||Link(dir))throw PluginErrors.Unavailable("Staging path not trusted.");
            path=Path.Combine(dir,Sha(artifact.RelativePath)+".bin");
        }
        var temp=path+".tmp-"+Guid.NewGuid().ToString("N");
        try
        {
            var buffer=new byte[64*1024];long count=0;
            using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using(var output=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None,buffer.Length,FileOptions.Asynchronous|FileOptions.WriteThrough))
            {
                int read;
                while((read=await source.ReadAsync(buffer,ct))>0)
                {
                    count+=read;
                    if(count>artifact.Size)throw PluginErrors.Conflict("Staged artifact length mismatch.");
                    digest.AppendData(buffer,0,read);await output.WriteAsync(buffer.AsMemory(0,read),ct);
                }
                if(count!=artifact.Size||!string.Equals(Convert.ToHexString(digest.GetHashAndReset()),artifact.Sha256,StringComparison.OrdinalIgnoreCase))
                    throw PluginErrors.Conflict("Staged artifact length or digest mismatch.");
                await output.FlushAsync(ct);output.Flush(true);
            }
            using var gate=Lock();
            if(File.Exists(path))
            {
                if(Link(path))throw PluginErrors.Unavailable("Staged artifact path is not trusted.");
                using var retained=File.OpenRead(path);
                if(retained.Length!=artifact.Size||!string.Equals(Convert.ToHexString(SHA256.HashData(retained)),artifact.Sha256,StringComparison.OrdinalIgnoreCase))
                    throw PluginErrors.Conflict("Retained artifact differs; do not overwrite.");
            }
            else File.Move(temp,path,false);
        }
        finally {if(File.Exists(temp))File.Delete(temp);}
    }
    /// <summary>Returns only a currently verified read handle to the exact retained artifact.
    /// Never exposes a staging filesystem path to a consumer, nor grants permission to transfer it.</summary>
    public async Task<FileStream> OpenVerifiedArtifactAsync(PluginDownloadBinding binding,string taskId,
        DownloadArtifact artifact,CancellationToken ct=default)
    {
        Validate(binding);
        if(!SafeDigest(artifact.Sha256)||artifact.Size is <=0 or >2L*1024*1024*1024||
            !PluginPackageInspector.TryNormalizeEntryName(artifact.RelativePath,false,out var normalized)||normalized!=artifact.RelativePath)
            throw PluginErrors.InvalidRequest("Invalid retained artifact.");
        FileStream? input=null;
        try
        {
            string path;
            using(Lock())
            {
                var receipt=ReadCandidateUnlocked(binding);
                if(receipt is null||receipt.TaskId!=taskId||receipt.Candidates.Any(c=>!c.Verified||
                    !SafeDigest(c.Artifact.Sha256)||c.Artifact.Size<0||
                    !PluginPackageInspector.TryNormalizeEntryName(c.Artifact.RelativePath,false,out var n)||n!=c.Artifact.RelativePath)||
                    receipt.Candidates.Select(c=>c.Artifact.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=receipt.Candidates.Count||
                    receipt.Candidates.Count(c=>c.Artifact==artifact)!=1)
                    throw PluginErrors.Conflict("Retained candidate receipt is not verified.");
                // The encrypted original request must still exist and match the immutable binding.
                ReadSourceUnlocked(binding);
                path=Path.Combine(_root,"staging",binding.OperationId,Sha(artifact.RelativePath)+".bin");
                if(!SafeStagingPath(path))throw PluginErrors.Unavailable("Retained artifact path is unavailable.");
                input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,64*1024,FileOptions.Asynchronous|FileOptions.SequentialScan);
            }
            if(input.Length!=artifact.Size||
                !string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(input,ct)),artifact.Sha256,StringComparison.OrdinalIgnoreCase)||
                input.Length!=artifact.Size||!SafeStagingPath(path))
                throw PluginErrors.Conflict("Retained artifact changed.");
            input.Position=0;
            var result=input;input=null;return result;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException)
        {throw PluginErrors.Unavailable("Retained artifact is unavailable.");}
        finally{if(input is not null)await input.DisposeAsync();}
    }

    private static bool SafeStagingPath(string path)
    {
        // A staging path is built solely from the host-owned vault, operation digest and
        // artifact-name digest. Reject reparse points on the file and every parent.
        try
        {
            var file=File.GetAttributes(path);
            if((file&(FileAttributes.Directory|FileAttributes.ReparsePoint))!=0)return false;
            for(var parent=Directory.GetParent(path);parent is not null;parent=parent.Parent)
            {
                var flags=File.GetAttributes(parent.FullName);
                if((flags&FileAttributes.Directory)==0||(flags&FileAttributes.ReparsePoint)!=0)return false;
            }
            return true;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or ArgumentException)
        {return false;}
    }

    public void RecordCandidate(PluginDownloadCandidateReceipt receipt)
    {
        Validate(receipt.Binding);
        if(!ExtraPluginProvider.Token(receipt.TaskId)||receipt.Candidates.Count is <1 or >100||
            receipt.Candidates.Any(c=>c.Artifact.Size<0||!PluginPackageInspector.TryNormalizeEntryName(c.Artifact.RelativePath,false,out var path)||path!=c.Artifact.RelativePath||
                c.Verified&&!SafeDigest(c.Artifact.Sha256)))
            throw PluginErrors.InvalidRequest("Invalid staged candidate receipt.");
        using var gate=Lock();
        var existing=ReadCandidateUnlocked(receipt.Binding);
        if(existing is not null)
        {
            if(JsonSerializer.Serialize(existing)!=JsonSerializer.Serialize(receipt))throw PluginErrors.Conflict("Download candidate receipt is immutable.");
            return;
        }
        WriteAtomic(CandidatePath(receipt.Binding),JsonSerializer.SerializeToUtf8Bytes(receipt));
    }
}