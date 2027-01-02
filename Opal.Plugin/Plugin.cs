using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Opal.Plugin;

public sealed class Plugin(IApplicationPaths paths, IXmlSerializer xml) : BasePlugin<MediaBrowser.Model.Plugins.BasePluginConfiguration>(paths, xml)
{
    public override string Name => "Opal Companion";
    // Keep this ID: Jellyfin identifies the plugin by it, so existing installs upgrade in place.
    public override Guid Id => new("9453bc65-ea62-4df9-b57d-fd1d5a8e9430");
    public override string Description => "Optional Home, resumable library sync and instant notifications for Opal.";
}

public sealed class Services : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost host)
    {
        services.AddSingleton<ChangeJournal>();
        services.AddSingleton<IHostedService>(p => p.GetRequiredService<ChangeJournal>());
        services.AddSingleton<PushNotificationService>();
        services.AddSingleton<IHostedService>(p => p.GetRequiredService<PushNotificationService>());
        services.AddSingleton<VisualHintsService>();
        services.AddSingleton<PlaybackHintsService>();
        services.AddSingleton<TrailerResolverService>();
        services.AddSingleton<InventoryIndexCache>();
    }
}
