using System.Security.Cryptography;
using System.Text.Json;

namespace OpenList.Plugin.Hosting;

public sealed record PluginPendingInstall(string PluginId,string Version,string StagingName,string TreeSha256,
    PluginStateEntry? Previous,PluginStateEntry Next,PluginReceiptRecord? Receipt);

public sealed record PluginLegacyDeletionMigration(IReadOnlyList<string> EligiblePlugins,int RejectedLines,int ActiveLines);

public sealed partial class PluginStateStore
{
    internal void BeginPendingInstall(PluginPendingInstall intent)
    {
        lock(_sync)
        {
            using var diskGate=EnterDiskGate();
            var doc=ReadUnlocked();
            ValidateIntent(intent);
            if(doc.PendingInstall is not null || doc.PendingRemovals.Contains(intent.PluginId) ||
                !MatchesCurrent(doc,intent))
                throw new PluginHostException(PluginHostErrorCode.Conflict,"Plugin lifecycle changed; review again.");
            // Verify receipt capacity and identity before recording or moving anything.
            AddReceipt(doc,intent.Receipt);
            if(intent.Receipt is not null)doc.LifecycleReceipts.Remove(intent.Receipt.RequestId);
            doc.PendingInstall=intent;
            WriteUnlocked(doc);
        }
    }

    /// <summary>Resume only the exact reviewed package. Invalid/missing evidence leaves the intent untouched and host unavailable.</summary>
    internal PluginStateDocument RecoverPendingLifecycle()
    {
        // The prototype deliberately cannot authorize lifecycle recovery,
        // even while its cooperative handle is held. Installer entry points
        // also use this method; do not inspect or replay old receipts here.
        if (_options.RequirePrototypeRootFence || _options.PrototypeRootFence is not null)
            throw new PluginHostException(PluginHostErrorCode.Unavailable,
                "Prototype root lease does not authorize plugin lifecycle recovery or activation.");
        lock(_sync)
        {
            using var diskGate=EnterDiskGate();
            var doc=ReadUnlocked();
            if(doc.PendingInstall is { } intent)
            {
                ValidateIntent(intent);
                if(!MatchesCurrent(doc,intent)) throw Unresolved();
                // Prepare the joint state/receipt write before modifying the package folder.
                AddReceipt(doc,intent.Receipt);
                var root=Path.GetFullPath(Path.Combine(_options.DataDirectory,"packages"));
                var package=Path.Combine(root,intent.PluginId);
                var staging=Path.Combine(package,intent.StagingName);
                var final=Path.Combine(package,intent.Version);
                try
                {
                    if(IsLink(root)||IsLink(package)||IsLink(staging)||IsLink(final))throw Unresolved();
                    var hasStaging=Directory.Exists(staging);var hasFinal=Directory.Exists(final);
                    if(hasStaging==hasFinal)throw Unresolved();
                    var available=hasStaging?staging:final;
                    if(!string.Equals(HashPackageTree(available,_options),intent.TreeSha256,StringComparison.Ordinal))throw Unresolved();
                    if(hasStaging)Directory.Move(staging,final);
                    doc.Plugins[intent.PluginId]=intent.Next;
                    doc.PendingInstall=null;
                    WriteUnlocked(doc);
                }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or CryptographicException)
                {throw Unresolved();}
            }
            MigrateLegacyDeletions(doc);
            var changed=false;
            foreach(var id in doc.PendingRemovals.ToArray())
            {
                if(doc.Plugins.ContainsKey(id))throw Unresolved();
                var root=Path.GetFullPath(Path.Combine(_options.DataDirectory,"packages"));
                var path=Path.Combine(root,id);
                if(IsLink(root)||IsLink(path))continue;
                try
                {
                    if(Directory.Exists(path))Directory.Delete(path,true);
                    doc.PendingRemovals.Remove(id);changed=true;
                }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){ /* retry only this exact uninstalled ID */ }
            }
            if(changed)WriteUnlocked(doc);
            return doc;
        }
    }

    /// <summary>Commit classification and accepted cleanup IDs first, then archive exact legacy bytes.
    /// A retry of the same digest never re-enqueues an already processed deletion.</summary>
    private void MigrateLegacyDeletions(PluginStateDocument doc)
    {
        var source=Path.Combine(_options.DataDirectory,"pending-deletions.txt");
        if(!File.Exists(source))return;
        try
        {
            if(IsLink(source)||new FileInfo(source).Length>1024*1024)throw Unresolved();
            var raw=File.ReadAllBytes(source);
            var sha=Convert.ToHexString(SHA256.HashData(raw));
            if(!doc.LegacyDeletionMigrations.ContainsKey(sha))
            {
                if(doc.LegacyDeletionMigrations.Count>=1000)throw Unresolved();
                var eligible=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var active=0;var rejected=0;
                var text=new System.Text.UTF8Encoding(false,true).GetString(raw).TrimStart('\uFEFF');
                var root=Path.GetFullPath(Path.Combine(_options.DataDirectory,"packages"));
                foreach(var line in text.Split('\n').Select(l=>l.TrimEnd('\r')).Where(l=>!string.IsNullOrWhiteSpace(l)))
                {
                    var parts=line.Replace('\\','/').Split('/');
                    if(parts.Length!=2 || parts[0]!="packages" || !PluginManifestValidator.IsValidPluginId(parts[1]))
                    {rejected++;continue;}
                    var id=parts[1];
                    if(doc.Plugins.ContainsKey(id)){active++;continue;}
                    if(IsLink(root)||IsLink(Path.Combine(root,id))){rejected++;continue;}
                    eligible.Add(id);
                }
                doc.PendingRemovals.UnionWith(eligible);
                doc.LegacyDeletionMigrations.Add(sha,new PluginLegacyDeletionMigration(eligible.Order(StringComparer.Ordinal).ToArray(),rejected,active));
                WriteUnlocked(doc);
            }
            // A legacy writer may publish another version; do not archive different bytes.
            if(!SHA256.HashData(File.ReadAllBytes(source)).AsSpan().SequenceEqual(SHA256.HashData(raw)))throw Unresolved();
            var archive=Path.Combine(_options.DataDirectory,"pending-deletions.legacy."+sha+".txt");
            if(IsLink(archive))throw Unresolved();
            if(File.Exists(archive))
            {
                if(!SHA256.HashData(File.ReadAllBytes(archive)).AsSpan().SequenceEqual(SHA256.HashData(raw)))throw Unresolved();
                File.Delete(source);
            }
            else File.Move(source,archive,false);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException)
        {throw Unresolved();}
    }
    private static bool MatchesCurrent(PluginStateDocument doc,PluginPendingInstall intent)
    {
        doc.Plugins.TryGetValue(intent.PluginId,out var prior);
        return JsonSerializer.Serialize(prior,Json)==JsonSerializer.Serialize(intent.Previous,Json);
    }
    private static void ValidateIntent(PluginPendingInstall p)
    {
        if(p is null || !PluginManifestValidator.IsValidPluginId(p.PluginId) ||
            !PluginSemVer.TryParse(p.Version,out _) || p.StagingName is null || !p.StagingName.StartsWith(".staging-",StringComparison.Ordinal) ||
            !Guid.TryParseExact(p.StagingName[9..],"N",out _) || p.TreeSha256 is null || p.TreeSha256.Length!=64 ||
            !p.TreeSha256.All(char.IsAsciiHexDigit) || p.Next is null || !p.Next.Enabled || p.Next.DesiredVersion!=p.Version ||
            p.Next.PendingVersion!=p.Version || new[]{p.Next.PreviousVersion,p.Next.ActiveVersion}.Any(v=>v is not null && !PluginSemVer.TryParse(v,out _)) ||
            p.Receipt is not null && !ValidReceipt(p.Receipt.RequestId,p.Receipt))throw Unresolved();
    }
    private static PluginHostException Unresolved()=>new(PluginHostErrorCode.Unavailable,"Reviewed plugin package commit is unresolved; preserve evidence for manual recovery.");
    private static bool IsLink(string path)
    {
        // File.Exists may be false for dangling links; inspect the entry when possible.
        try{return (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0;}
        catch(FileNotFoundException){return false;}
        catch(DirectoryNotFoundException){return false;}
    }

    internal static string HashPackageTree(string root,PluginHostOptions options)
    {
        if(!Directory.Exists(root) || IsLink(root))throw Unresolved();
        var files=new List<(string Path,string Relative)>();var directoryNames=new List<string>();var dirs=new Stack<string>();dirs.Push(root);
        var entryCount=0;long total=0;
        while(dirs.TryPop(out var current))
        {
            foreach(var path in Directory.EnumerateFileSystemEntries(current))
            {
                if(++entryCount>options.MaxPackageEntries || IsLink(path))throw Unresolved();
                if(Directory.Exists(path)){directoryNames.Add(Path.GetRelativePath(root,path).Replace((char)92,(char)47));dirs.Push(path);}
                else if(File.Exists(path))
                {
                    var relative=Path.GetRelativePath(root,path).Replace('\\','/');
                    if(!PluginPackageInspector.TryNormalizeEntryName(relative,false,out var normalized)||normalized!=relative)throw Unresolved();
                    total=checked(total+new FileInfo(path).Length);
                    if(total>options.MaxExpandedBytes)throw Unresolved();
                    files.Add((path,relative));
                }
                else throw Unresolved();
            }
        }
        if(files.Count==0)throw Unresolved();
        using var combined=new MemoryStream();
        using(var writer=new BinaryWriter(combined,System.Text.Encoding.UTF8,true))
        {
            foreach(var dir in directoryNames.Order(StringComparer.Ordinal)){writer.Write("directory");writer.Write(dir);}
            foreach(var file in files.OrderBy(x=>x.Relative,StringComparer.Ordinal))
            {
                writer.Write("file");writer.Write(file.Relative);
                using var input=new FileStream(file.Path,FileMode.Open,FileAccess.Read,FileShare.Read);
                writer.Write(input.Length);writer.Write(SHA256.HashData(input));
            }
        }
        return Convert.ToHexString(SHA256.HashData(combined.ToArray()));
    }
}