using System.Net;
using System.Net.Sockets;
using Jellyfin.Plugin.SceneXray.Services;
using Jellyfin.Plugin.SceneXray.Share;
using Jellyfin.Plugin.SceneXray.Sharing;
using Xunit;

namespace Jellyfin.Plugin.SceneXray.Tests;

/// <summary>Library picks that point at nothing, and a sharing service reachable only over IPv4.</summary>
public class OnboardingTests
{
    private static readonly Guid Movies = Guid.Parse("0c8a1f3e6a5f4c6f9a5b2b9d9e1f0a11");
    private static readonly Guid Shows = Guid.Parse("7d2e5b4c3a2f4e1d8c7b6a5f4e3d2c1b");

    [Fact]
    public void NoPickIsEveryLibrary()
    {
        var scope = LibraryScope.Resolve([], [Movies, Shows]);
        Assert.True(scope.All);
        Assert.Empty(scope.Stale);
    }

    [Fact]
    public void PicksThatMatchNothingFallBackToEveryLibrary()
    {
        // The reported case: two saved ids, neither a library any more. Before, this analysed nothing.
        var scope = LibraryScope.Resolve(["11111111111111111111111111111111", "22222222-2222-2222-2222-222222222222"], [Movies, Shows]);
        Assert.True(scope.All);
        Assert.Equal(2, scope.Stale.Length);
    }

    [Fact]
    public void StalePicksAreDroppedAndLiveOnesKept()
    {
        var scope = LibraryScope.Resolve([Movies.ToString("N"), "33333333333333333333333333333333"], [Movies, Shows]);
        Assert.False(scope.All);
        Assert.Equal([Movies], scope.Ids);
        Assert.Single(scope.Stale);
    }

    [Fact]
    public void MalformedAndDuplicatePicksDoNotThrow()
    {
        var scope = LibraryScope.Resolve(["not-a-guid", "", Shows.ToString("D").ToUpperInvariant(), Shows.ToString("N")], [Movies, Shows]);
        Assert.Equal([Shows], scope.Ids);
        Assert.Equal(["not-a-guid"], scope.Stale);
    }

    [Fact]
    public void QueriesFilterOnTheLibrariesFolders()
    {
        // Items carry their physical folder as top parent, never the library: GitHub issue #1, where any
        // ticked library matched 0 titles. Each library is widened to its folders; one with none keeps its id.
        var moviesA = Guid.Parse("a0000000000000000000000000000001");
        var moviesB = Guid.Parse("a0000000000000000000000000000002");
        var showsA = Guid.Parse("b0000000000000000000000000000001");
        var folders = new Dictionary<Guid, Guid[]> { [Movies] = [moviesA, moviesB], [Shows] = [showsA, moviesA] };
        Guid[] FoldersOf(Guid id) => folders.TryGetValue(id, out var f) ? f : [];

        Assert.Equal([Movies, moviesA, moviesB, Shows, showsA], LibraryScope.WithFolders([Movies, Shows], FoldersOf));
        Assert.Equal([Shows, showsA, moviesA], LibraryScope.WithFolders([Shows], FoldersOf));
        var lone = Guid.Parse("c0000000000000000000000000000001");
        Assert.Equal([lone], LibraryScope.WithFolders([lone], FoldersOf));
    }

    [Fact]
    public void AddressFamiliesAreInterleaved()
    {
        var v6a = IPAddress.Parse("2001:db8::1");
        var v6b = IPAddress.Parse("2001:db8::2");
        var v4a = IPAddress.Parse("192.0.2.1");
        var v4b = IPAddress.Parse("192.0.2.2");
        Assert.Equal([v6a, v4a, v6b, v4b], ConnectFallback.Order([v6a, v6b, v4a, v4b]));
        Assert.Equal([v4a, v6a, v4b], ConnectFallback.Order([v4a, v4b, v6a, v4a]));
    }

    [Fact]
    public async Task ABrokenIPv6AddressFallsBackToIPv4()
    {
        // The reported case: the IPv6 route goes nowhere, so its connect never finishes.
        var v6 = IPAddress.Parse("2001:db8::1");
        var v4 = IPAddress.Parse("192.0.2.1");
        var tried = new List<IPAddress>();
        await using var stream = await ConnectFallback.ConnectAsync(
            "share.example",
            443,
            (_, _) => Task.FromResult(new[] { v6, v4 }),
            async (ep, ct) =>
            {
                tried.Add(ep.Address);
                if (ep.Address.Equals(v6))
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }

                return new MemoryStream();
            },
            TimeSpan.FromMilliseconds(200),
            CancellationToken.None);
        Assert.Equal([v6, v4], tried);
    }

    [Fact]
    public async Task EveryAddressFailingSaysWhyForEach()
    {
        var ex = await Assert.ThrowsAsync<IOException>(async () => await ConnectFallback.ConnectAsync(
            "share.example",
            443,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("2001:db8::1"), IPAddress.Parse("192.0.2.1") }),
            async (ep, ct) =>
            {
                if (ep.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }

                throw new SocketException((int)SocketError.ConnectionRefused);
            },
            TimeSpan.FromMilliseconds(100),
            CancellationToken.None));
        Assert.Contains("2001:db8::1: no answer", ex.Message);
        Assert.Contains("192.0.2.1: ConnectionRefused", ex.Message);
        Assert.Contains("IPv6", ex.Message);
    }

    [Fact]
    public async Task TheCallersCancellationStillWins()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await ConnectFallback.ConnectAsync(
            "share.example",
            443,
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("192.0.2.1") }),
            async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return new MemoryStream(); },
            TimeSpan.FromSeconds(30),
            cts.Token));
    }

    [Fact]
    public async Task TheRealHandlerReachesALocalServer()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serve = Task.Run(async () =>
        {
            using var c = await listener.AcceptTcpClientAsync();
            var s = c.GetStream();
            var buf = new byte[4096];
            _ = await s.ReadAsync(buf);
            var body = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"u8.ToArray();
            await s.WriteAsync(body);
        });
        using var http = new HttpClient(ConnectFallback.Handler()) { Timeout = TimeSpan.FromSeconds(10) };
        Assert.Equal("ok", await http.GetStringAsync($"http://127.0.0.1:{port}/"));
        await serve;
        listener.Stop();
    }

    [Fact]
    public void ConnectFailuresKeepTheirDetail()
    {
        var inner = new IOException("Could not connect to any of share.example's addresses (2001:db8::1: no answer in 3 s).");
        var wrapped = new HttpRequestException("wrapped (share.example:443)", inner);
        Assert.StartsWith("Could not connect to any of share.example's", SharingService.Unreachable(wrapped));
        Assert.Contains("60 seconds", SharingService.Unreachable(new TaskCanceledException("x", new TimeoutException())));
    }
}
