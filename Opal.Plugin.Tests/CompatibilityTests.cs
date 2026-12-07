using Opal.Plugin;
using Microsoft.AspNetCore.Mvc;
using System.Reflection;
using System.Runtime.CompilerServices;
using Xunit;

// Guards what installed servers and the Opal app rely on: the app calls /Opal/... and
// servers have the plugin installed under this ID, so updates install in place.
public sealed class CompatibilityTests
{
    [Fact] public void ControllerServesOnlyOpalRoute()
    {
        var routes = typeof(OpalController).GetCustomAttributes<RouteAttribute>().Select(r => r.Template).ToArray();
        Assert.Equal(new[] { "Opal" }, routes);
    }

    [Fact] public void PluginKeepsOriginalIdSoInstallsUpgradeInPlace()
    {
        var plugin = (Plugin)RuntimeHelpers.GetUninitializedObject(typeof(Plugin));
        Assert.Equal(new Guid("9453bc65-ea62-4df9-b57d-fd1d5a8e9430"), plugin.Id);
        Assert.Equal("Opal Companion", plugin.Name);
    }
}
