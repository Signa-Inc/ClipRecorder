using System.Net;
using Ghostclip.Core;

namespace Ghostclip.Core.Tests;

public class UpdateClientTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
    public void Dispose() => File.Delete(_path);

    private const string Feed = "http://127.0.0.1:8123/latest";
    private const string Latest = "https://api.github.com/repos/Signa-Inc/ClipRecorder/releases/latest";
    private const string Setup = "https://github.com/Signa-Inc/ClipRecorder/releases/download/v1.10.0/ClipRecorder_Setup.exe";
    private const string Hash = "sha256:ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
    private static readonly Version Current = new(1, 2, 0, 0);

    private static string Release(string url = Setup) => $$"""
        {"tag_name":"v1.10.0","assets":[{"name":"ClipRecorder.zip"},
         {"name":"ClipRecorder_Setup.exe","size":3,"digest":"{{Hash}}","browser_download_url":"{{url}}"}]}
        """;

    private sealed class Server(params HttpResponseMessage[] replies) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("ClipRecorder", request.Headers.UserAgent.ToString());
            Requests.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(replies[Requests.Count - 1]);
        }
    }

    private static HttpResponseMessage Reply(string body) => new() { Content = new StringContent(body) };
    private static HttpResponseMessage Redirect(string url) => new(HttpStatusCode.Found) { Headers = { Location = new Uri(url) } };

    [Fact]
    public async Task A_refusal_is_not_the_same_as_nothing_newer()
    {
        using var client = new UpdateClient(null, new Server(new HttpResponseMessage(HttpStatusCode.Forbidden)));
        await Assert.ThrowsAsync<HttpRequestException>(() => client.CheckAsync(Current, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("v1.2.0")]
    [InlineData("v1.1.9")]
    [InlineData("v2.0")]
    [InlineData("2.0.0")]
    [InlineData("v2.0.0-beta")]
    [InlineData("v2.0.0.0")]
    [InlineData("v2.+1.0")]
    public async Task Ignores_old_or_invalid_tags(string tag)
    {
        using var client = new UpdateClient(null, new Server(Reply(Release().Replace("v1.10.0", tag))));
        Assert.Null(await client.CheckAsync(Current, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("ClipRecorder_Setup.exe", "wrong.exe")]
    [InlineData("sha256:", "sha512:")]
    [InlineData(Hash, "")]
    [InlineData("ba7816", "zz7816")]
    [InlineData("size\":3", "size\":0")]
    [InlineData("github.com", "github.com.evil.test")]
    [InlineData("https:", "http:")]
    [InlineData("github.com", "user@github.com")]
    [InlineData("github.com", "github.com:8443")]
    [InlineData("Signa-Inc/ClipRecorder", "gabrielolvv/ghostclip")]
    [InlineData("tag_name", "name")]
    [InlineData("{", "[")]
    public async Task Rejects_untrusted_or_incomplete_releases(string before, string after)
    {
        using var client = new UpdateClient(null, new Server(Reply(Release().Replace(before, after))));
        Assert.Null(await client.CheckAsync(Current, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("http://127.1:8123/latest")]
    [InlineData("http://localhost:8123/latest")]
    [InlineData("http://127.0.0.1/latest")]
    [InlineData("http://127.0.0.1:0/latest")]
    [InlineData("http://127.0.0.1:8123@example.org/latest")]
    [InlineData("https://127.0.0.1:8123/latest")]
    [InlineData("https://github.com/latest")]
    public async Task Invalid_override_sends_nothing(string feed)
    {
        var server = new Server();
        using var client = new UpdateClient(feed, server);
        Assert.Null(await client.CheckAsync(Current, TestContext.Current.CancellationToken));
        Assert.Empty(server.Requests);
    }

    [Fact]
    public async Task Does_not_follow_redirects_from_release_api()
    {
        var server = new Server(Redirect("https://example.org/latest"));
        using var client = new UpdateClient(null, server);
        Assert.Null(await client.CheckAsync(Current, TestContext.Current.CancellationToken));
        Assert.Equal([Latest], server.Requests);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8124/setup")]
    [InlineData(Setup)]
    public async Task Test_asset_must_stay_on_the_feed_port(string url)
    {
        using var client = new UpdateClient(Feed, new Server(Reply(Release(url))));
        Assert.Null(await client.CheckAsync(Current, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Checks_only_metadata_then_downloads_and_verifies_on_request()
    {
        const string cdn = "https://release-assets.githubusercontent.com/file";
        var server = new Server(Reply(Release()), Redirect(cdn), Reply("abc"));
        using var client = new UpdateClient(null, server);
        var stop = TestContext.Current.CancellationToken;
        var update = await client.CheckAsync(Current, stop);
        Assert.NotNull(update);
        Assert.Equal("1.10.0", update.Version);
        Assert.Equal([Latest], server.Requests);
        using var file = await client.DownloadAsync(update, _path, stop);
        Assert.Equal(3, file.Length);
        Assert.Equal([Latest, Setup, cdn], server.Requests);
    }

    [Theory]
    [InlineData("ab")]
    [InlineData("abcd")]
    [InlineData("abd")]
    public async Task Refuses_short_long_or_corrupt_setup(string body)
    {
        using var client = new UpdateClient(Feed, new Server(Reply(Release("http://127.0.0.1:8123/setup")), Reply(body)));
        var stop = TestContext.Current.CancellationToken;
        var update = await client.CheckAsync(Current, stop);
        Assert.NotNull(update);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadAsync(update, _path, stop));
    }

    [Fact]
    public async Task Checks_the_stream_even_if_the_declared_length_matches()
    {
        var response = Reply("abcd");
        response.Content.Headers.ContentLength = 3;
        using var client = new UpdateClient(null, new Server(Reply(Release()), response));
        var stop = TestContext.Current.CancellationToken;
        var update = await client.CheckAsync(Current, stop);
        Assert.NotNull(update);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadAsync(update, _path, stop));
        Assert.True(new FileInfo(_path).Length <= 3);
    }

    [Fact]
    public async Task Rejects_a_second_redirect_to_an_unknown_host()
    {
        const string cdn = "https://objects.githubusercontent.com/file";
        var server = new Server(Reply(Release()), Redirect(cdn), Redirect("https://unknown.example/setup"));
        using var client = new UpdateClient(null, server);
        var stop = TestContext.Current.CancellationToken;
        var update = await client.CheckAsync(Current, stop);
        Assert.NotNull(update);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadAsync(update, _path, stop));
        Assert.Equal([Latest, Setup, cdn], server.Requests);
    }

    [Theory]
    [InlineData(null, "https://release-assets.githubusercontent.com.evil.test/file")]
    [InlineData(null, "http://github.com/setup")]
    [InlineData(Feed, "http://127.0.0.1:8124/setup")]
    [InlineData(Feed, Setup)]
    public async Task Stops_before_following_unsafe_redirect(string? feed, string to)
    {
        var server = new Server(Reply(Release(feed == null ? Setup : "http://127.0.0.1:8123/setup")), Redirect(to));
        using var client = new UpdateClient(feed, server);
        var stop = TestContext.Current.CancellationToken;
        var update = await client.CheckAsync(Current, stop);
        Assert.NotNull(update);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadAsync(update, _path, stop));
        Assert.Equal(2, server.Requests.Count);
    }
}
