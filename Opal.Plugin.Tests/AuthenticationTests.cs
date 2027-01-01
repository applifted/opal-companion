using Opal.Plugin;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.TV;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Security.Claims;
using Xunit;

public sealed class AuthenticationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("not-a-user")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task CallerWithoutUserCannotReadOrMutateAnyEndpoint(string? id)
    {
        var users = new Mock<IUserManager>(MockBehavior.Strict);
        var library = new Mock<ILibraryManager>(MockBehavior.Strict);
        var userData = new Mock<IUserDataManager>(MockBehavior.Strict);
        var host = new Mock<IServerApplicationHost>(MockBehavior.Strict);
        var paths = new Mock<IApplicationPaths>();
        paths.SetupGet(p => p.DataPath).Returns(Path.GetTempPath());
        using var journal = new ChangeJournal(paths.Object, library.Object, userData.Object);
        using var push = new PushNotificationService(
            paths.Object,
            library.Object,
            users.Object,
            userData.Object,
            host.Object,
            NullLogger<PushNotificationService>.Instance);

        var controller = new OpalController(
            users.Object,
            library.Object,
            new Mock<IDtoService>().Object,
            new Mock<ITVSeriesManager>().Object,
            new Mock<IUserViewManager>().Object,
            userData.Object,
            new Mock<ISimilarItemsManager>(MockBehavior.Strict).Object,
            new Mock<IPlaylistManager>().Object,
            journal,
            push);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(
                    new ClaimsIdentity(id is null ? [] : [new Claim("Jellyfin-UserId", id)], "test")),
            },
        };

        Assert.IsType<UnauthorizedResult>(controller.Capabilities());
        Assert.IsType<UnauthorizedResult>(await controller.Home());
        Assert.IsType<UnauthorizedResult>(controller.Changes());
        Assert.IsType<UnauthorizedResult>(controller.Reconcile());
        Assert.IsType<UnauthorizedResult>(controller.Reconcile("Movie:0"));
        Assert.IsType<UnauthorizedResult>(controller.Inventory());
        Assert.IsType<UnauthorizedResult>(await controller.Detail(Guid.NewGuid().ToString("N")));
        Assert.IsType<UnauthorizedResult>(await controller.Trailers(Guid.NewGuid().ToString("N")));
        Assert.IsType<UnauthorizedResult>(controller.Hydrate(new HydrateRequest { ItemIds = [Guid.NewGuid().ToString("N")] }));
        Assert.IsType<UnauthorizedResult>(controller.Collections());
        Assert.IsType<UnauthorizedResult>(controller.Playlists());
        Assert.IsType<UnauthorizedResult>(await controller.RemovePlaylistItem(Guid.NewGuid(), Guid.NewGuid()));
        Assert.IsType<UnauthorizedResult>(await controller.Person(Guid.NewGuid()));
        Assert.IsType<UnauthorizedResult>(controller.RegisterPush(new PushRegistrationRequest()));
        Assert.IsType<UnauthorizedResult>(controller.UnregisterPush("device-1"));
        Assert.IsType<UnauthorizedResult>(await controller.TestPush());
    }
}
