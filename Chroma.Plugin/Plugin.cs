using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Chroma.Plugin;

public sealed class Plugin(IApplicationPaths paths, IXmlSerializer xml) : BasePlugin<MediaBrowser.Model.Plugins.BasePluginConfiguration>(paths, xml)
{
    public override string Name => "Chroma Companion";
    public override Guid Id => new("9453bc65-ea62-4df9-b57d-fd1d5a8e9430");
    public override string Description => "Optional Home and resumable library sync for Chroma.";
}

public sealed class Services : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost host)
    {
        services.AddSingleton<ChangeJournal>();
        services.AddSingleton<IHostedService>(p => p.GetRequiredService<ChangeJournal>());
    }
}
