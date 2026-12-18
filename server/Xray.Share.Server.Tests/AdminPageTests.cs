using System.Net;
using Jellyfin.Plugin.SceneXray.Sharing;
using Microsoft.AspNetCore.Http;
using static Xray.Share.Server.Tests.Synth;

namespace Xray.Share.Server.Tests;

/// <summary>The read-only stats page: only on the admin port, and nothing from the database unescaped.</summary>
public sealed class AdminPageTests : IClassFixture<AdminPageTests.WithAdminPort>
{
    private const int Port = 9090;
    private readonly WithAdminPort _f;

    public AdminPageTests(WithAdminPort f) => _f = f;

    public sealed class WithAdminPort : ShareFixture
    {
        public WithAdminPort() => Settings["Share:AdminPort"] = Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<(int Status, string Body, IHeaderDictionary Headers)> GetAsync(string path, int localPort)
    {
        var ctx = await _f.Factory.Server.SendAsync(c =>
        {
            c.Request.Method = "GET";
            c.Request.Path = path;
            c.Connection.LocalPort = localPort;
        });
        using var reader = new StreamReader(ctx.Response.Body);
        return (ctx.Response.StatusCode, await reader.ReadToEndAsync(), ctx.Response.Headers);
    }

    [Fact]
    public async Task ThePageIsNotOnTheApiPort()
    {
        var (status, _, _) = await GetAsync("/", 8080);
        Assert.Equal(404, status);
    }

    [Fact]
    public async Task ThePageShowsCountsAndRecentSubmissionsWithTheInviteNoteEscaped()
    {
        _f.Credits.Cast[Key(1301)] = [100];
        var invite = await _f.InviteAsync("<b>bob</b>");
        var me = await _f.MemberAsync(invite);
        var r = await me.SubmitAsync(new SubmissionRequest(Movie(1301, Fingerprint(3600, 1301), [Person(100, [10, 500])]), null, null, null));
        Assert.Equal(SubmissionResult.Accepted, r.Status);

        var (status, body, headers) = await GetAsync("/", Port);
        Assert.Equal(200, status);
        Assert.StartsWith("text/html", headers.ContentType.ToString());
        Assert.Contains("default-src 'none'", headers.ContentSecurityPolicy.ToString());
        Assert.Contains("&lt;b&gt;bob&lt;/b&gt;", body);
        Assert.DoesNotContain("<b>bob</b>", body);
        Assert.Contains("https://www.themoviedb.org/movie/1301", body);
    }

    [Fact]
    public async Task ARejectionIsCountedAndListed()
    {
        long before = AdminCounters.RejectedCount;
        AdminCounters.Rejected("anchors: <84> windows");
        var (_, body, _) = await GetAsync("/", Port);
        Assert.True(AdminCounters.RejectedCount > before); // process-wide: other test classes add to it in parallel
        Assert.Contains("anchors: &lt;84&gt; windows", body);
    }

    [Theory]
    [InlineData("movie:tmdb:196", "https://www.themoviedb.org/movie/196")]
    [InlineData("episode:tvdb:72227:s11e21", "https://thetvdb.com/dereferrer/series/72227")]
    [InlineData("movie:imdb:tt0088763", "https://www.imdb.com/title/tt0088763/")]
    public void TitleKeysLinkToTheirSource(string key, string url) => Assert.Contains($"href=\"{url}\"", AdminPage.TitleLink(key));

    [Fact]
    public void AnOddKeyIsShownAsTextOnly()
    {
        string html = AdminPage.TitleLink("movie:tmdb:\"><script>");
        Assert.DoesNotContain("href", html);
        Assert.DoesNotContain("<script>", html);
    }
}
