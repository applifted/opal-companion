using Opal.Plugin;
using MediaBrowser.Model.Querying;
using Xunit;

public sealed class ChangesTests
{
    [Fact] public void ChangedItemsCarryOnlyTheFieldsOpalStoresForListItems()
    {
        var options = OpalController.ChangesOptions;
        Assert.True(options.EnableUserData);
        Assert.Equal(
            new[] { ItemFields.Overview, ItemFields.Genres, ItemFields.DateCreated,
                ItemFields.Studios, ItemFields.OriginalTitle, ItemFields.ProviderIds }.Order(),
            options.Fields.Order());
    }
}
