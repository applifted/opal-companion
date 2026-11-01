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
    public void CallerWithoutUserCannotReadAnyEndpoint(string? id)
    {
        var users = new Mock<IUserManager>(MockBehavior.Strict);
        var library = new Mock<ILibraryManager>(MockBehavior.Strict);
        var paths = new Mock<IApplicationPaths>(); paths.SetupGet(p => p.DataPath).Returns(Path.GetTempPath());
        using var journal = new ChangeJournal(paths.Object, library.Object, new Mock<IUserDataManager>().Object);
        var controller = new ChromaController(users.Object, library.Object, new Mock<IDtoService>().Object,
            new Mock<ITVSeriesManager>().Object, new Mock<IUserViewManager>().Object, journal);
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext {
            User = new ClaimsPrincipal(new ClaimsIdentity(id is null ? [] : [new Claim("Jellyfin-UserId", id)], "test")) } };
        Assert.IsType<UnauthorizedResult>(controller.Capabilities());
        Assert.IsType<UnauthorizedResult>(controller.Home());
        Assert.IsType<UnauthorizedResult>(controller.Changes());
    }
}
