using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Chroma.Plugin;

public sealed class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths paths, IXmlSerializer xml) : base(paths, xml)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "Chroma Companion";
    public override Guid Id => new("9453bc65-ea62-4df9-b57d-fd1d5a8e9430");
    public override string Description => "Faster library syncing and optional on-demand trailer streaming for Chroma.";

    public IEnumerable<PluginPageInfo> GetPages() =>
    [
        new PluginPageInfo
        {
            Name = Name,
            EmbeddedResourcePath = $"{GetType().Namespace}.Configuration.configPage.html",
        },
    ];
}

public sealed class Services : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost host)
    {
        services.AddSingleton<ChangeJournal>();
        services.AddSingleton<IHostedService>(p => p.GetRequiredService<ChangeJournal>());
        services.AddSingleton<IManagedToolManager, ManagedToolManager>();
        services.AddSingleton<ITrailerToolResolver, TrailerToolResolver>();
        services.AddSingleton<TrailerCacheStore>();
        services.AddSingleton<IYouTubeStreamResolver, YoutubeExplodeResolver>();
        services.AddSingleton<ITrailerProcessRunner, ProcessTrailerRunner>();
        services.AddSingleton<TrailerStreamService>();
        services.AddSingleton<IHostedService>(p => p.GetRequiredService<TrailerStreamService>());
    }
}
