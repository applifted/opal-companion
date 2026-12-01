using Opal.Plugin;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Mvc;
using Moq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Xunit;

// Guards the rename from Chroma to Opal: released app builds call /Chroma/... and
// existing servers have the plugin installed under its original ID.
public sealed class CompatibilityTests
{
    [Fact] public void ControllerServesOpalAndLegacyChromaRoutes()
    {
        var routes = typeof(OpalController).GetCustomAttributes<RouteAttribute>().Select(r => r.Template).ToArray();
        Assert.Contains("Opal", routes);
        Assert.Contains("Chroma", routes);
    }

    [Fact] public void PluginKeepsOriginalIdSoInstallsUpgradeInPlace()
    {
        var plugin = (Plugin)RuntimeHelpers.GetUninitializedObject(typeof(Plugin));
        Assert.Equal(new Guid("9453bc65-ea62-4df9-b57d-fd1d5a8e9430"), plugin.Id);
        Assert.Equal("Opal Companion", plugin.Name);
    }

    [Fact] public void StartupReplacesLegacyChromaJournal()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, ChangeJournal.LegacyFileName), "{}\n");
        var paths = new Mock<IApplicationPaths>(); paths.SetupGet(p => p.DataPath).Returns(directory);
        try
        {
            using var journal = new ChangeJournal(paths.Object, new Mock<ILibraryManager>().Object, new Mock<IUserDataManager>().Object);
            journal.StartAsync(default).GetAwaiter().GetResult();
            Assert.False(File.Exists(Path.Combine(directory, ChangeJournal.LegacyFileName)));
            Assert.True(File.Exists(Path.Combine(directory, ChangeJournal.FileName)));
            Assert.NotNull(journal.Read(Guid.NewGuid(), "policy", null, 1).Cursor);
        }
        finally { Directory.Delete(directory, true); }
    }
}
