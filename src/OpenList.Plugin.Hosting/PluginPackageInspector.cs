using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using OpenList.Plugin.Abstractions;

namespace OpenList.Plugin.Hosting;

/// <summary>一次插件包预检的结果（只解析与校验，不执行入口代码）。</summary>
public sealed class PluginPackageInspection
{
    public bool Valid => Issues.All(i => !i.IsError);
    public PluginManifest? Manifest { get; init; }
    public string Sha256 { get; init; } = string.Empty;
    public long PackageBytes { get; init; }
    public int EntryCount { get; init; }
    public long ExpandedBytes { get; init; }
    public IReadOnlyList<string> Files { get; init; } = [];
    public IReadOnlyList<PluginIssue> Issues { get; init; } = [];
}

/// <summary>
/// 插件包（zip）安全预检与展开：限制包大小、条目数、展开体积，拒绝路径越界、
/// 重复路径、符号链接与缺失清单 / 入口程序集。
/// </summary>
public static class PluginPackageInspector
{
    private static readonly JsonSerializerOptions ManifestJson = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static async Task<PluginPackageInspection> InspectAsync(
        string packagePath, PluginHostOptions options, CancellationToken ct = default)
    {
        var issues = new List<PluginIssue>();
        if (!File.Exists(packagePath))
        {
            issues.Add(new PluginIssue("package.missing", "插件包文件不存在。"));
            return new PluginPackageInspection { Issues = issues };
        }

        var info = new FileInfo(packagePath);
        var sha = await ComputeSha256Async(packagePath, ct);
        if (info.Length > options.MaxPackageBytes)
        {
            issues.Add(new PluginIssue("package.tooLarge", $"插件包超过大小上限 {options.MaxPackageBytes} 字节。"));
            return new PluginPackageInspection
            {
                Sha256 = sha,
                PackageBytes = info.Length,
                Issues = issues,
            };
        }

        var files = new List<string>();
        long expandedBytes = 0;
        PluginManifest? manifest = null;
        int entryCount = 0;
        long manifestSize = 0;

        try
        {
            await using var stream = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 81920, useAsync: true);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                entryCount++;
                if (entryCount > options.MaxPackageEntries)
                {
                    issues.Add(new PluginIssue("package.tooManyEntries", $"插件包条目数超过上限 {options.MaxPackageEntries}。"));
                    break;
                }

                var rawName = entry.FullName;
                if (!TryNormalizeEntryName(rawName, entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'), out var normalized))
                {
                    issues.Add(new PluginIssue("package.path", $"包内路径越界或不合法：{rawName}", Path: rawName));
                    continue;
                }

                if (!seen.Add(normalized))
                {
                    issues.Add(new PluginIssue("package.duplicatePath", $"包内存在重复路径：{normalized}", Path: normalized));
                    continue;
                }

                if (IsSymbolicLink(entry))
                {
                    issues.Add(new PluginIssue("package.symlink", $"包内不允许符号链接：{normalized}", Path: normalized));
                    continue;
                }

                if (normalized.EndsWith('/')) continue;

                expandedBytes += entry.Length;
                if (expandedBytes > options.MaxExpandedBytes)
                {
                    issues.Add(new PluginIssue("package.expandedTooLarge", $"插件包展开后超过上限 {options.MaxExpandedBytes} 字节。"));
                    break;
                }

                files.Add(normalized);

                if (!string.Equals(normalized, "plugin.json", StringComparison.OrdinalIgnoreCase)) continue;
                manifestSize = entry.Length;
                if (manifestSize > options.MaxManifestBytes)
                {
                    issues.Add(new PluginIssue("manifest.tooLarge", "plugin.json 超过大小上限。", Path: normalized));
                    continue;
                }
                try
                {
                    await using var manifestStream = entry.Open();
                    using var reader = new StreamReader(manifestStream);
                    var json = await reader.ReadToEndAsync(ct);
                    manifest = JsonSerializer.Deserialize<PluginManifest>(json, ManifestJson);
                }
                catch (Exception ex) when (ex is JsonException or NotSupportedException or IOException)
                {
                    issues.Add(new PluginIssue("manifest.invalid", $"plugin.json 解析失败：{ex.Message}", Path: normalized));
                }
            }
        }
        catch (InvalidDataException ex)
        {
            issues.Add(new PluginIssue("package.invalid", $"不是有效的 zip 插件包：{ex.Message}"));
        }

        if (manifest is null && issues.Count == 0)
            issues.Add(new PluginIssue("package.missingManifest", "插件包根目录缺少 plugin.json。"));

        if (manifest is not null)
        {
            issues.AddRange(PluginManifestValidator.ValidateStructure(manifest));
            var entry = (manifest.EntryAssembly ?? string.Empty).Replace('\\', '/');
            if (!string.IsNullOrEmpty(entry) && !files.Contains(entry, StringComparer.OrdinalIgnoreCase))
                issues.Add(new PluginIssue("package.missingEntryAssembly", $"插件包缺少入口程序集 {entry}。", Path: entry));
        }

        return new PluginPackageInspection
        {
            Manifest = manifest,
            Sha256 = sha,
            PackageBytes = info.Length,
            EntryCount = entryCount,
            ExpandedBytes = expandedBytes,
            Files = files,
            Issues = issues,
        };
    }

    /// <summary>把已通过预检的插件包解压到目标目录（目标目录必须不存在或为空）。</summary>
    public static async Task ExtractAsync(
        string packagePath, string destinationDirectory, PluginHostOptions options, CancellationToken ct = default)
    {
        var fullDestination = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(fullDestination);
        long written = 0;

        await using var stream = new FileStream(packagePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 81920, useAsync: true);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var count = 0;
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (++count > options.MaxPackageEntries)
                throw new PluginHostException(PluginHostErrorCode.InvalidRequest, "插件包条目数超过上限。");
            if (!TryNormalizeEntryName(entry.FullName, entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'), out var normalized))
                throw new PluginHostException(PluginHostErrorCode.InvalidRequest, $"包内路径不合法：{entry.FullName}");
            if (!seen.Add(normalized))
                throw new PluginHostException(PluginHostErrorCode.InvalidRequest, $"包内存在重复路径：{normalized}");
            if (IsSymbolicLink(entry))
                throw new PluginHostException(PluginHostErrorCode.InvalidRequest, $"包内不允许符号链接：{normalized}");

            var target = Path.GetFullPath(Path.Combine(fullDestination, normalized.Replace('/', Path.DirectorySeparatorChar)));
            var prefix = fullDestination.EndsWith(Path.DirectorySeparatorChar)
                ? fullDestination
                : fullDestination + Path.DirectorySeparatorChar;
            if (!target.StartsWith(prefix, StringComparison.Ordinal))
                throw new PluginHostException(PluginHostErrorCode.InvalidRequest, $"包内路径越界：{entry.FullName}");

            if (normalized.EndsWith('/'))
            {
                Directory.CreateDirectory(target);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using var input = entry.Open();
            await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 81920, useAsync: true);
            var buffer = new byte[81920];
            int read;
            while ((read = await input.ReadAsync(buffer, ct)) > 0)
            {
                written += read;
                if (written > options.MaxExpandedBytes)
                    throw new PluginHostException(PluginHostErrorCode.InvalidRequest, "插件包展开后超过大小上限。");
                await output.WriteAsync(buffer.AsMemory(0, read), ct);
            }
        }
    }

    public static async Task<string> ComputeSha256Async(string path, CancellationToken ct = default)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 81920, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    internal static bool TryNormalizeEntryName(string rawName, bool isDirectory, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(rawName)) return false;
        if (rawName.IndexOf('\0') >= 0) return false;
        var name = rawName.Replace('\\', '/');
        if (name.StartsWith('/')) return false;
        if (name.Length >= 2 && name[1] == ':') return false;
        var segments = name.Split('/');
        // 目录条目末尾为空段（以 / 结尾），去掉后再逐段校验。
        var last = isDirectory ? segments.Length - 1 : segments.Length;
        var cleaned = new List<string>(segments.Length);
        for (var i = 0; i < last; i++)
        {
            var segment = segments[i];
            if (segment.Length == 0 || segment is "." or "..") return false;
            if (segment.Any(c => c is ':' or '<' or '>' or '"' or '|' or '?' or '*' || char.IsControl(c))) return false;
            if (segment.EndsWith(' ') || segment.EndsWith('.')) return false;
            cleaned.Add(segment);
        }
        if (isDirectory && cleaned.Count == 0) return false;
        normalized = string.Join('/', cleaned) + (isDirectory ? "/" : string.Empty);
        return true;
    }

    private static bool IsSymbolicLink(ZipArchiveEntry entry)
    {
        // Unix 文件模式存放在 ExternalAttributes 的高 16 位；0xA000 为符号链接。
        var mode = (entry.ExternalAttributes >> 16) & 0xF000;
        return mode == 0xA000;
    }
}
