using System;
using System.Net;
using System.Threading.Tasks;
using Xunit;

namespace Jellyfin.Server.Integration.Tests.Controllers;

public sealed class TranscodeCacheControllerTests : IClassFixture<JellyfinApplicationFactory>
{
    private readonly JellyfinApplicationFactory _factory;
    private static string? _accessToken;

    public TranscodeCacheControllerTests(JellyfinApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Requests_WithoutAuthentication_Unauthorized()
    {
        var client = _factory.CreateClient();
        var url = $"Videos/{Guid.NewGuid()}/TranscodeCache";

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(url, TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync(url, null, TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.DeleteAsync(url + "/1", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Theory]
    [InlineData("videoCodec=h264%20-i%20x")]
    [InlineData("audioCodec=aac%22%20-y")]
    [InlineData("segmentContainer=..%2Fts")]
    [InlineData("subtitleCodec=a%20b")]
    [InlineData("level=a%20b")]
    public async Task PrepareTranscode_InvalidParameter_BadRequest(string query)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.AddAuthHeader(_accessToken ??= await AuthHelper.CompleteStartupAsync(client));

        var response = await client.PostAsync($"Videos/{Guid.NewGuid()}/TranscodeCache?{query}", null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Requests_NonexistentItem_NotFound()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.AddAuthHeader(_accessToken ??= await AuthHelper.CompleteStartupAsync(client));
        var url = $"Videos/{Guid.NewGuid()}/TranscodeCache";

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(url, TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync(url + "?videoCodec=h264", null, TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync(url + "/1", TestContext.Current.CancellationToken)).StatusCode);
    }
}
