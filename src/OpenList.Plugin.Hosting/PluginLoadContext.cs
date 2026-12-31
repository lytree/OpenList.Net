using System.Reflection;
using System.Runtime.Loader;
using OpenList.Plugin.Abstractions;
using OpenList.Plugin.Scraper;
using OpenList.Plugin.Storage;
using OpenList.Plugin.Subtitle;
using OpenList.Plugin.Download;
using OpenList.Plugin.Preview;
using OpenList.Plugin.Notification;
using OpenList.Plugin.Event;

namespace OpenList.Plugin.Hosting;

/// <summary>
/// 每个插件包独立的可回收 <see cref="AssemblyLoadContext"/>：
/// SDK 契约程序集由宿主共享（保证类型同一性），其余依赖优先从包内解析，
/// 使不同插件可以引用同名但不同版本的私有依赖。
/// </summary>
internal sealed class PluginLoadContext : AssemblyLoadContext
{
    private static readonly IReadOnlyDictionary<string, Assembly> SharedAssemblies = BuildShared();

    private readonly AssemblyDependencyResolver? _resolver;
    private readonly string _packageDirectory;

    public PluginLoadContext(string entryAssemblyPath, string packageDirectory)
        : base("OpenList.Plugin:" + Path.GetFileName(packageDirectory) + ":" + Guid.NewGuid().ToString("N"),
            isCollectible: true)
    {
        _packageDirectory = packageDirectory;
        try
        {
            _resolver = new AssemblyDependencyResolver(entryAssemblyPath);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException)
        {
            // 没有 deps.json 的手工包仍可按目录内同名 dll 解析。
            _resolver = null;
        }
    }

    private static IReadOnlyDictionary<string, Assembly> BuildShared()
    {
        var map = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
        foreach (var assembly in new[]
                 {
                     typeof(IOpenListPlugin).Assembly,
                     typeof(IStoragePlugin).Assembly,
                     typeof(IScraperPlugin).Assembly,
                     typeof(ISubtitlePlugin).Assembly,
                     typeof(IDownloadPlugin).Assembly,
                     typeof(IPreviewPlugin).Assembly,
                     typeof(INotificationPlugin).Assembly,
                     typeof(IEventHandlerPlugin).Assembly,
                 })
        {
            map[assembly.GetName().Name!] = assembly;
        }
        return map;
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        if (assemblyName.Name is null) return null;
        if (SharedAssemblies.TryGetValue(assemblyName.Name, out var shared)) return shared;

        var resolved = _resolver?.ResolveAssemblyToPath(assemblyName);
        if (resolved is not null && File.Exists(resolved)) return LoadFromAssemblyPath(resolved);

        var local = Path.Combine(_packageDirectory, assemblyName.Name + ".dll");
        if (File.Exists(local)) return LoadFromAssemblyPath(local);

        var nested = Path.Combine(_packageDirectory, "lib", assemblyName.Name + ".dll");
        if (File.Exists(nested)) return LoadFromAssemblyPath(nested);

        // 交回默认上下文解析宿主 / 框架程序集。
        return null;
    }

    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
    {
        var resolved = _resolver?.ResolveUnmanagedDllToPath(unmanagedDllName);
        return resolved is not null ? LoadUnmanagedDllFromPath(resolved) : IntPtr.Zero;
    }
}
