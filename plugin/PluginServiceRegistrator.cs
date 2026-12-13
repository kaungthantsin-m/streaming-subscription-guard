using Jellyfin.Plugin.SubscriptionGuard.Enforcement;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.SubscriptionGuard;

/// <summary>Registers Subscription Guard's background enforcement service with Jellyfin's DI.</summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddHostedService<EnforcementHostedService>();
        serviceCollection.AddHostedService<PrerollHostedService>();
        serviceCollection.AddHostedService<TrialHostedService>();

        // Jellyfin's intro API. The Android TV client asks for intros and prepends
        // them to its own queue, which is the only route that reaches the ~42% of
        // streams that ignore PlayCommand.
        serviceCollection.AddSingleton<MediaBrowser.Controller.Library.IIntroProvider,
            Jellyfin.Plugin.SubscriptionGuard.Intros.NoticeIntroProvider>();
    }
}
