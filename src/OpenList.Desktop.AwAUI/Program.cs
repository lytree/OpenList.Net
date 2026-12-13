using AwAUI;
using AwAUI.Desktop;
using AwAUI.Platform;
using AwAUI.Themes.Fluent;

namespace OpenList.Desktop.AwAUI;

/// <summary>
/// 应用入口（组合根）：桌面平台元包在启动时注册当前 OS 的窗口与 GPU 后端，
/// <see cref="AwAppBuilder"/> 负责装配平台、渲染后端与文本引擎；关闭主窗口即退出。
/// </summary>
public static class Program
{
    public static int Main(string[] args)
    {
        return AwAppBuilder.Create()
            .UsePlatformDetect()
            .UseSoftwareRenderer()
            .UseDefaultTextEngine()
            .UseWindow(options =>
            {
                options.Title = "OpenList AwAUI（实验）";
                options.Size = new Size(960, 640);
            })
            .ConfigureHost(host => host.UseFluentTheme())
            .Run(new MainPage());
    }
}
