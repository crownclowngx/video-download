using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Microsoft.Extensions.DependencyInjection;
using VideoDownload.Infrastructure.Video2X;
using VideoDownload.Optimization;
using VideoDownload.Manifests;
using VideoDownload.Infrastructure;
using VideoDownload.Infrastructure.Extraction;
using VideoDownload.Infrastructure.Media;
using VideoDownload.Infrastructure.Network;
using VideoDownload.Infrastructure.Storage;
using VideoDownload.Providers.Bilibili;
using VideoDownload.Providers.Bimsa;
using VideoDownload.Providers.DingTalk;
using VideoDownload.Providers.NetEase;
using VideoDownload.Providers.Open163;
using VideoDownload.Providers.Pirsa;
using VideoDownload.Providers.Slmath;
using VideoDownload.Providers.Study163;
using VideoDownload.Providers.YouTube;
using VideoDownload.Providers.Vimeo;
using VideoDownload.Providers.Xiaohongshu;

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
            var dingTalk = (Environment.GetEnvironmentVariable("SHILIU_DINGTALK") ?? "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            services
                .AddSingleton(LocalData.Default())
                .AddSingleton<IManifestFiles, ManifestFiles>()
                .AddSingleton<ManifestLibrary>()
                .AddSingleton<SubscriptionSources>()
                .AddSingleton<ISubscriptionResolver>(p => p.GetRequiredService<SubscriptionSources>())
                .AddSingleton<IPublicationStore, PublicationStore>()
                .AddSingleton<GiteeRepository>()
                .AddSingleton<IRecommendationDirectory, GiteeDirectory>()
                .AddSingleton<RecommendedCourses>()
                .AddSingleton<Subscriptions>()
                .AddSingleton<IWorkspaceStore, WorkspaceFile>()
                .AddSingleton<IOutputStorage, OutputStorage>()
                .AddSingleton<Workspace>()
                .AddSingleton<IUserWorkspace>(p => p.GetRequiredService<Workspace>())
                .AddSingleton<AppPreferences>(p => p.GetRequiredService<Workspace>().Preferences)
                .AddSingleton<IMediaToolSettings>(p => p.GetRequiredService<Workspace>().Preferences)
                .AddSingleton<ITemporaryFiles, TemporaryDirectory>()
                .AddSingleton<Bandwidth>()
                .AddSingleton<ITransferMonitor>(provider => provider.GetRequiredService<Bandwidth>())
                .AddSingleton<ITransferBudget>(provider => provider.GetRequiredService<Bandwidth>())
                .AddSingleton<ITemporaryStorage, TemporaryCleanup>()
                .AddSingleton<MediaTools>()
                .AddSingleton(p => new ExtractionManager(p.GetRequiredService<LocalData>(), YouTubeSite.CheckRelease))
                .AddSingleton<IExtractionChannel>(p => p.GetRequiredService<ExtractionManager>())
                .AddSingleton<IExtractionManagement>(p => p.GetRequiredService<ExtractionManager>())
                .AddSingleton<IMediaExtractor, MediaExtractor>()
                .AddBilibili()
                .AddDingTalk(Enum.GetValues<DingKind>().Where(kind =>
                    dingTalk.Contains(kind.ToString(), StringComparer.OrdinalIgnoreCase)).ToArray())
                .AddSingleton<BimsaClient>()
                .AddSingleton<ISite, BimsaSite>()
                .AddSingleton<ISite, PirsaSite>()
                .AddSingleton<ISite, SlmathSite>()
                .AddSingleton<CourseHttp>()
                .AddSingleton<CourseTransfer>()
                .AddSingleton<StudyAccount>()
                .AddSingleton<OpenAccount>()
                .AddSingleton<IAuthProvider>(p => p.GetRequiredService<StudyAccount>())
                .AddSingleton<IAuthProvider>(p => p.GetRequiredService<OpenAccount>())
                .AddSingleton<ISite, StudySite>()
                .AddSingleton<ISite, OpenSite>()
                .AddSingleton(p =>
                {
                    var settings = p.GetRequiredService<Workspace>().Preferences;
                    return YouTubeTransfer.Create(p.GetRequiredService<ITransferBudget>(), () => settings.RangesPerFile);
                })
                .AddSingleton<IYouTubeBrowser, YouTubeBrowser>()
                .AddSingleton(p => new YouTubeLogin(p.GetRequiredService<LocalData>(),
                    p.GetRequiredService<IExtractionChannel>(), browser: p.GetRequiredService<IYouTubeBrowser>(),
                    recovery: Environment.GetEnvironmentVariable("SHILIU_YOUTUBE_RECOVERY") switch
                    {
                        "offline" => YouTubeRecoveryMode.Offline,
                        "online" => YouTubeRecoveryMode.Online,
                        "scheduled" => YouTubeRecoveryMode.Scheduled,
                        _ => YouTubeRecoveryMode.Disabled
                    }))
                .AddSingleton(p => new YouTubeAccount(p.GetRequiredService<YouTubeLogin>()))
                .AddSingleton<IAuthProvider>(p => p.GetRequiredService<YouTubeAccount>())
                .AddSingleton<VimeoAccount>()
                .AddSingleton<IAuthProvider>(p => p.GetRequiredService<VimeoAccount>())
                .AddSingleton<IVimeoPlayer, VimeoPlayer>()
                .AddSingleton(p =>
                {
                    var settings = p.GetRequiredService<AppPreferences>();
                    return VimeoTransfer.Create(p.GetRequiredService<ITransferBudget>(), () => settings.RangesPerFile);
                })
                .AddSingleton<ISite>(p => new VimeoSite(p.GetRequiredService<IVimeoPlayer>(),
                    p.GetRequiredService<VimeoTransfer>(), p.GetRequiredService<MediaTools>(),
                    p.GetRequiredService<IOutputStorage>()))
                .AddSingleton<XiaohongshuLinks>()
                .AddSingleton<XiaohongshuAccount>()
                .AddSingleton<IAuthProvider>(p => p.GetRequiredService<XiaohongshuAccount>())
                .AddSingleton<ISite, XiaohongshuSite>()
                .AddSingleton<ISite>(p => new YouTubeSite(p.GetRequiredService<IMediaExtractor>(),
                    p.GetRequiredService<YouTubeTransfer>(), p.GetRequiredService<MediaTools>(),
                    p.GetRequiredService<IOutputStorage>(), p.GetRequiredService<YouTubeAccount>(), playlists: true))
                .AddSingleton(new InputRouting(WebInputs.Candidates,
                    Specialized: [YouTubeSite.SiteId, VimeoSite.SiteId, XiaohongshuSite.SiteId]))
                .AddSingleton<Sites>()
                .AddSingleton<InputResolver>()
                .AddSingleton<IManifestOverview, SlmathOverview>()
                .AddSingleton<IManifestOverview, BimsaOverview>()
                .AddSingleton<IManifestOverview, YouTubeOverview>()
                .AddSingleton<ManifestDownloads>()
                .AddSingleton<DownloadQueue>()
                .AddSingleton<MainWindow>();

            if (!OperatingSystem.IsMacOS())
            {
                services.AddSingleton<ClipScratch>()
                    .AddSingleton<OutputReservations>()
                    .AddSingleton<IClipStorage, LocalOutputs>()
                    .AddSingleton<IVideoEngine, EngineHost>()
                    .AddSingleton<IClipProcessor, ClipProcessor>()
                    .AddSingleton<IOptimizationStore, OptimizationStore>()
                    .AddSingleton<OptimizationQueue>();
            }

            // 启动时检查依赖和生命周期配置，避免到第一次解析或下载时才发现漏注册。
            var provider = services.BuildServiceProvider(
                new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }
            );
            // 本地清单只接受已绑定的内部请求，不参与网址和分享文案的认领。
            var local = provider.GetRequiredService<ManifestDownloads>();
            provider.GetRequiredService<Sites>().All.Add(local.Id, local);
            if (provider.GetService<ClipScratch>() is { } scratch)
                _ = Task.Run(scratch.Recover);
            desktop.Exit += (_, _) => provider.Dispose();
            desktop.MainWindow = provider.GetRequiredService<MainWindow>();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
