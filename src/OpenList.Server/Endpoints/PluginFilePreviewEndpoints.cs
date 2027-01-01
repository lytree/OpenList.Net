using Microsoft.EntityFrameworkCore;
using OpenList.Core.Interfaces;
using OpenList.Core.Models;
using OpenList.Core.Security;
using OpenList.Infrastructure.Data;
using OpenList.Infrastructure.Services;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Hosting;
using OpenList.Plugin.Preview;
using OpenList.Vfs;

namespace OpenList.Server.Endpoints;

public sealed record PluginFilePreviewResult(bool Available,string? Kind=null,string? ContentBase64=null);

internal static class PluginFilePreviewEndpoints
{
    private static string? Setting(IConfiguration c,string key)=>c["OpenList:Plugins:Consumers:Preview:"+key];
    internal static async Task<IResult> RunAsync(FsGetReq input,HttpContext ctx,IFileSystemService fs,IMetaService meta,
        MountService mounts,bool probe,CancellationToken ct)
    {
        ctx.Response.Headers.CacheControl="no-store";
        ctx.Response.Headers.XContentTypeOptions="nosniff";
        IResult Fallback()=>Results.Ok(Resp<PluginFilePreviewResult>.Ok(new(false)));
        IResult Denied()=>Results.Ok(Resp<PluginFilePreviewResult>.Fail("preview resource unavailable",RespCodes.NotFound));
        var config=ctx.RequestServices.GetRequiredService<IConfiguration>();
        var providerId=Setting(config,"ProviderId");
        var instanceId=Setting(config,"InstanceId")??"default";
        var host=ctx.RequestServices.GetService<PluginHost>();
        if(!string.Equals(Setting(config,"Enabled"),"true",StringComparison.OrdinalIgnoreCase)||host is null||string.IsNullOrWhiteSpace(providerId))return Fallback();
        var principal=ctx.User.ToUser();
        if(ctx.User.Identity?.IsAuthenticated!=true||principal.Id<=0)return Denied();
        var db=ctx.RequestServices.GetRequiredService<OpenListDbContext>();
        var path=FsEndpoints.Clean(input.Path);
        var extension=Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        if(extension.Length is <1 or >16||!extension.All(char.IsAsciiLetterOrDigit))return Fallback();

        var actualDriver=mounts.FindDriverForPath(path);
        if(actualDriver is null)return Denied();
        var upath=new UPath(path);
        if(!host.TryGetPreviewProvider(providerId,out var provider))return Fallback();
        long revision;
        try{revision=host.SettingsStore.GetRevision(provider.PluginId,instanceId);}
        catch(PluginHostException){return Fallback();}
        async ValueTask<bool> Authorized(CancellationToken token)
        {
            if(!string.Equals(Setting(config,"Enabled"),"true",StringComparison.OrdinalIgnoreCase)||
                Setting(config,"ProviderId")!=providerId||(Setting(config,"InstanceId")??"default")!=instanceId||
                !ReferenceEquals(actualDriver,mounts.FindDriverForPath(path)))return false;
            if(!host.TryGetPreviewProvider(providerId,out var current)||current.PluginId!=provider.PluginId||current.PluginVersion!=provider.PluginVersion||
                host.SettingsStore.GetRevision(current.PluginId,instanceId)!=revision)return false;
            var user=await db.Users.AsNoTracking().SingleOrDefaultAsync(x=>x.Id==principal.Id,token);
            if(user is null||user.Disabled)return false;
            if(await FsEndpoints.AccessGateAsync(meta,user,path,input.Password,token) is not null)return false;
            var listed=await fs.GetAsync(new FsGetReq{Path=path,Password=input.Password},user,token);
            return listed.Code==200&&listed.Data is {IsDir:false};
        }
        long size;DateTimeOffset modified;
        try
        {
            if(!await Authorized(ct)||!mounts.Root.FileExists(upath))return Denied();
            var entry=mounts.Root.GetFileEntry(upath);
            size=entry.Length;modified=entry.LastWriteTime;
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
        catch{return Denied();}
        async ValueTask<bool> ExactAuthorization(CancellationToken token)
        {
            try
            {
                if(!await Authorized(token)||!mounts.Root.FileExists(upath))return false;
                var current=mounts.Root.GetFileEntry(upath);
                return current.Length==size&&current.LastWriteTime==modified;
            }
            catch(OperationCanceledException) when(token.IsCancellationRequested){throw;}
            catch{return false;}
        }
        try
        {
            if(probe)
            {
                var formats=await provider.DescribeFormatsAsync(instanceId,ct);
                if(!await ExactAuthorization(ct))return Denied();
                return Results.Ok(Resp<PluginFilePreviewResult>.Ok(new(formats.Any(f=>f.Extension==extension&&size<=f.MaxSourceBytes))));
            }
            var source=new AuthorizedPreviewSource(extension,size,ExactAuthorization,async token=>
            {
                if(!await ExactAuthorization(token))throw PluginErrors.NotFound("preview source unavailable");
                // Read-only stream from the authorized mounted VFS; host wraps the lease with a byte cap.
                // No link, filesystem path, password or application service reaches the renderer.
                return mounts.Root.OpenFile(upath,FileMode.Open,FileAccess.Read,FileShare.Read);
            });
            var result=await provider.CreatePreviewAsync(instanceId,source,2*1024*1024,ct);
            if(!await ExactAuthorization(ct))return Denied();
            if(result.Outcome!=PreviewOutcome.Rendered)return Fallback();
            var kind=result.Kind switch{PreviewKind.PlainText=>"text",PreviewKind.Png=>"png",PreviewKind.Jpeg=>"jpeg",_=>null};
            return kind is null?Fallback():Results.Ok(Resp<PluginFilePreviewResult>.Ok(new(true,kind,Convert.ToBase64String(result.Content.Span))));
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
        catch(PluginException){return await ExactAuthorization(ct)?Fallback():Denied();}
        catch(PluginHostException){return await ExactAuthorization(ct)?Fallback():Denied();}
    }
}