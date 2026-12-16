using System;
using Avalonia;

namespace VideoDownload;

/// <summary>桌面进程入口。Avalonia 初始化完成后，由 App 在 UI 线程组装服务和主窗口。</summary>
internal static class Program
{
    [STAThread]
    public static int Main(string[] args) =>
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
