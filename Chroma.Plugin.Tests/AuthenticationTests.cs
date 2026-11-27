using Chroma.Plugin;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.TV;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using System.Security.Claims;
using Xunit;

public sealed class AuthenticationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("not-a-user")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task CallerWithoutUserCannotReadAnyEndpoint(string? id)
    {
        var users = new Mock<IUserManager>(MockBehavior.Strict);
        var library = new Mock<ILibraryManager>(MockBehavior.Strict);
        var paths = new Mock<IApplicationPaths>(); paths.SetupGet(p => p.DataPath).Returns(Path.GetTempPath());
        using var journal = new ChangeJournal(paths.Object, library.Object, new Mock<IUserDataManager>().Object);
        var cache = new TrailerCacheStore(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        var tools = new Mock<ITrailerToolResolver>();
        tools.Setup(t => t.Resolve(It.IsAny<PluginConfiguration>())).Returns(new ResolvedTools("/usr/bin/ffmpeg", null, null));
        using var trailers = new TrailerStreamService(
            cache,
            tools.Object,
            new Mock<ITrailerProcessRunner>().Object,
            new Mock<IYouTubeStreamResolver>().Object,
            managedTools: null,
            getConfig: () => new PluginConfiguration());
        var controller = new ChromaController(users.Object, library.Object, new Mock<IDtoService>().Object,
            new Mock<ITVSeriesManager>().Object, new Mock<IUserViewManager>().Object, journal, trailers);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(id is null ? [] : [new Claim("Jellyfin-UserId", id)], "test")),
            },
        };
        Assert.IsType<UnauthorizedResult>(controller.Capabilities());
        Assert.IsType<UnauthorizedResult>(controller.Home());
        Assert.IsType<UnauthorizedResult>(controller.Changes());
        Assert.IsType<UnauthorizedResult>(await controller.StreamTrailer(Guid.NewGuid()));
        Assert.IsType<UnauthorizedResult>(await controller.PrewarmTrailer(Guid.NewGuid()));
    }
}
