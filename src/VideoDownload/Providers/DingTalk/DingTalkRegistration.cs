using Microsoft.Extensions.DependencyInjection;
using VideoDownload.Infrastructure.Network;

namespace VideoDownload.Providers.DingTalk;

public static class DingTalkRegistration
{
    // 入口按实测分别开放。离线试验只能显式启用，不把未验收的能力默认宣称为可用。
    public static IServiceCollection AddDingTalk(this IServiceCollection services, params DingKind[] enabled)
    {
        var kinds = enabled.Distinct().ToArray();
        if (kinds.Length == 0) return services;
        foreach (var kind in kinds)
        {
            services.AddSingleton(p => new DingTalkAccount(kind, p.GetRequiredService<LocalData>(),
                new DingTalkBrowser(kind, p.GetRequiredService<LocalData>(), p.GetRequiredService<ITransferBudget>())));
            services.AddSingleton<IAuthProvider>(p => p.GetServices<DingTalkAccount>().Single(a => a.Kind == kind));
        }
        services.AddSingleton<IDingSource, DingTalkSource>();
        services.AddSingleton(p =>
        {
            var settings = p.GetRequiredService<AppPreferences>();
            return new DingTalkTransfer(p.GetRequiredService<ITransferBudget>(), new PublicMediaHandler(),
                () => settings.RangesPerFile);
        });
        services.AddSingleton<ISite, DingTalkSite>();
        return services;
    }
}
