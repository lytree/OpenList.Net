using Microsoft.Win32;
using System.Reflection;
using System.Runtime.Versioning;

namespace OpenList.Desktop.Services;

/// <summary>开机自启（Windows：HKCU\...\Run 注册表键；其他平台暂不支持）。</summary>
public static class AutostartHelper
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "OpenList.Desktop";

    public static bool IsSupported => OperatingSystem.IsWindows();

    /// <summary>
    /// 当前桌面端写入 Run 键的命令行。
    /// <para>
    /// 以宿主方式启动（<c>dotnet OpenList.Desktop.dll</c>，例如开发态或框架依赖直跑）时
    /// <see cref="Environment.ProcessPath"/> 是 dotnet.exe 而不是桌面端本体，必须把入口 dll 一并
    /// 写进命令行；否则开机时只会拉起一个不带参数的 dotnet 进程，桌面端根本不会出现。
    /// </para>
    /// </summary>
    public static string? GetStartupCommand()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe)) return null;
        var name = Path.GetFileNameWithoutExtension(exe);
        if (string.Equals(name, "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var entry = Assembly.GetEntryAssembly()?.Location;
            if (string.IsNullOrWhiteSpace(entry) ||
                !entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                return null;
            return $"\"{exe}\" \"{entry}\"";
        }
        return $"\"{exe}\"";
    }

    public static bool IsEnabled()
    {
        if (!OperatingSystem.IsWindows()) return false;
        return IsEnabledCore();
    }

    /// <summary>注册表里当前登记的启动命令行；未登记返回 null。</summary>
    public static string? GetRegisteredCommand()
    {
        if (!OperatingSystem.IsWindows()) return null;
        return GetRegisteredCommandCore()?.Trim();
    }

    public static void SetEnabled(bool enabled)
    {
        if (!OperatingSystem.IsWindows()) return;
        SetEnabledCore(enabled, GetStartupCommand());
    }

    [SupportedOSPlatform("windows")]
    private static string? GetRegisteredCommandCore()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) as string;
    }

    [SupportedOSPlatform("windows")]
    private static bool IsEnabledCore()
    {
        var registered = GetRegisteredCommandCore();
        if (string.IsNullOrWhiteSpace(registered)) return false;
        var expected = GetStartupCommand();
        // 指向旧路径 / 缺少参数的旧条目都不算正确启用：界面据此显示为关闭，
        // 用户重新打开开关时会覆盖修正，而不是把失效命令行继续留在注册表里。
        return expected is not null
            && string.Equals(registered.Trim(), expected, StringComparison.OrdinalIgnoreCase);
    }

    [SupportedOSPlatform("windows")]
    private static void SetEnabledCore(bool enabled, string? command)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enabled && command is not null)
            key.SetValue(ValueName, command, RegistryValueKind.String);
        else
            key.DeleteValue(ValueName, throwOnMissingValue: false);
    }
}
