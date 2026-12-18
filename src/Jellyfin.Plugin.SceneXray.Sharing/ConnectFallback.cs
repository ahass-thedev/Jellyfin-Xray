using System.Net;
using System.Net.Sockets;

namespace Jellyfin.Plugin.SceneXray.Sharing;

/// <summary>
/// Connects to the sharing service one address at a time, giving each a few seconds, IPv6 and
/// IPv4 interleaved (RFC 8305 §4). .NET's own handler tries the addresses in order and waits on
/// each as long as the operating system does, so a server whose IPv6 route is broken (a second
/// network interface still holding an IPv6 address, say) spent the whole request timeout on the
/// first IPv6 address and never tried IPv4, where curl falls back at once.
/// </summary>
public static class ConnectFallback
{
    /// <summary>How long one address gets before the next is tried.</summary>
    public static readonly TimeSpan PerAddress = TimeSpan.FromSeconds(3);

    /// <summary>A handler for the sharing service's HttpClient. Share one: it pools connections.</summary>
    public static SocketsHttpHandler Handler() => new()
    {
        ConnectCallback = (ctx, ct) => ConnectAsync(ctx.DnsEndPoint.Host, ctx.DnsEndPoint.Port, ResolveAsync, SocketConnectAsync, PerAddress, ct),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5), // pick up DNS changes
    };

    /// <summary>Interleaves the families, starting with the one the resolver put first.</summary>
    public static List<IPAddress> Order(IEnumerable<IPAddress> addresses)
    {
        var all = addresses.Distinct().ToList();
        if (all.Count == 0)
        {
            return all;
        }

        var first = all[0].AddressFamily;
        var a = new Queue<IPAddress>(all.Where(x => x.AddressFamily == first));
        var b = new Queue<IPAddress>(all.Where(x => x.AddressFamily != first));
        var ordered = new List<IPAddress>(all.Count);
        while (a.Count > 0 || b.Count > 0)
        {
            if (a.Count > 0)
            {
                ordered.Add(a.Dequeue());
            }

            if (b.Count > 0)
            {
                ordered.Add(b.Dequeue());
            }
        }

        return ordered;
    }

    public static async ValueTask<Stream> ConnectAsync(
        string host,
        int port,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>> connect,
        TimeSpan perAddress,
        CancellationToken ct)
    {
        IPAddress[] found = IPAddress.TryParse(host, out var literal) ? [literal] : await resolve(host, ct).ConfigureAwait(false);
        var addresses = Order(found);
        if (addresses.Count == 0)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }

        var failures = new List<string>();
        foreach (var address in addresses)
        {
            ct.ThrowIfCancellationRequested();
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(perAddress);
            try
            {
                return await connect(new IPEndPoint(address, port), attempt.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                failures.Add($"{address}: no answer in {perAddress.TotalSeconds:0} s");
            }
            catch (SocketException ex)
            {
                failures.Add($"{address}: {ex.SocketErrorCode}");
            }
        }

        bool anyV6 = addresses.Any(x => x.AddressFamily == AddressFamily.InterNetworkV6);
        throw new IOException(
            $"Could not connect to any of {host}'s addresses ({string.Join("; ", failures)})."
            + (anyV6 ? " Check the server's network connection, including IPv6." : " Check the server's network connection."));
    }

    private static Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) => Dns.GetHostAddressesAsync(host, ct);

    private static async ValueTask<Stream> SocketConnectAsync(IPEndPoint endPoint, CancellationToken ct)
    {
        var socket = new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(endPoint, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
