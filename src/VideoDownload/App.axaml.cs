using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;
using VideoDownload.Infrastructure.Extraction;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Providers.Bilibili;
using VideoDownload.Providers.NetEase;
using VideoDownload.Providers.Open163;
using VideoDownload.Providers.Study163;

namespace VideoDownload;

/// <summary>
/// 应用唯一的依赖组装入口。构建完成后只向容器请求根窗口，其余依赖均由构造函数传递。
/// </summary>
public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var services = new ServiceCollection();
            services
                .AddSingleton(LocalData.Default())
                .AddSingleton<Workspace>()
                .AddSingleton<Bandwidth>()
                .AddSingleton<ITransferBudget>(provider => provider.GetRequiredService<Bandwidth>())
                .AddSingleton<ITemporaryStorage, TemporaryCleanup>()
                .AddSingleton<MediaTools>()
                .AddSingleton(p => ExtractionTools.Default(p.GetRequiredService<LocalData>()))
                .AddSingleton<IExtractionChannel>(p => new ProcessChannel(
                    p.GetRequiredService<ExtractionTools>().Prepare, TimeSpan.FromSeconds(60)))
                .AddSingleton<IMediaExtractor, MediaExtractor>()
                .AddBilibili()
                .AddSingleton<CourseHttp>()
                .AddSingleton<CourseTransfer>()
                .AddSingleton<StudyAccount>()
                .AddSingleton<OpenAccount>()
                .AddSingleton<IAuthProvider>(p => p.GetRequiredService<StudyAccount>())
                .AddSingleton<IAuthProvider>(p => p.GetRequiredService<OpenAccount>())
                .AddSingleton<ISite, StudySite>()
                .AddSingleton<ISite, OpenSite>()
                // 阶段 A 仅注册本地候选识别，桌面应用尚未启用通用入口。
                .AddSingleton(new InputRouting(WebInputs.Candidates))
                .AddSingleton<Sites>()
                .AddSingleton<InputResolver>()
                .AddSingleton<DownloadQueue>()
                .AddSingleton<MainWindow>();

            // 启动时检查依赖和生命周期配置，避免到第一次解析或下载时才发现漏注册。
            var provider = services.BuildServiceProvider(
                new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
            );
            desktop.Exit += (_, _) => provider.Dispose();
            desktop.MainWindow = provider.GetRequiredService<MainWindow>();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
