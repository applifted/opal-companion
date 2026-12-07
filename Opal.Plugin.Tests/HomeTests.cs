using Opal.Plugin;
using MediaBrowser.Model.Querying;
using Xunit;

public sealed class HomeTests
{
    [Fact] public void HomeRowsCarryTheFieldsOpalStoresForListItems()
    {
        var options = OpalController.HomeOptions;
        Assert.True(options.EnableUserData);
        foreach (var field in new[] { ItemFields.Overview, ItemFields.Genres, ItemFields.DateCreated,
            ItemFields.Studios, ItemFields.OriginalTitle, ItemFields.ProviderIds })
        {
            Assert.Contains(field, options.Fields);
        }
    }
}
