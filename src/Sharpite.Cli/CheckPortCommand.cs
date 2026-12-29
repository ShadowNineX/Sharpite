using System.CommandLine;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Sharpite.Cli;

internal static class CheckPortCommand
{
    internal static Command Create()
    {
        var host = new Option<string>("--host", "-h") { Description = "Host to check. Defaults to localhost." };
        var port = new Option<int>("--port", "-p") { Description = "TCP port to check when no URL is given." };
        var url = new Option<string>("--url", "-u") { Description = "Use the host and port from this URL." };
        var check = new Command("checkport", "Check whether a TCP endpoint accepts a connection.") { host, port, url };
        check.SetAction(async (result, token) =>
        {
            var name = result.GetValue(host) ?? "localhost";
            var number = result.GetValue(port);
            if (result.GetValue(url) is { } address && !TryReadUrl(address, out name, out number))
            {
                Console.Error.WriteLine("Sharpite: use an absolute URL with a host and an explicit port, or an HTTP or HTTPS URL.");
                return 2;
            }
            if (Uri.CheckHostName(name) == UriHostNameType.Unknown || number is < 1 or > 65535)
            {
                Console.Error.WriteLine("Sharpite: specify a host and a port from 1 to 65535, or use --url.");
                return 2;
            }

            if (await CanConnectAsync(name, number, token)) return 0;
            Console.Error.WriteLine($"Sharpite: port {number} is not open on {name}.");
            return 1;
        });
        return new Command("tool", "Run development utilities.") { check };
    }

    internal static bool TryReadUrl(string url, out string host, out int port)
    {
        host = "";
        port = 0;
        var schemeEnd = url.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd <= 0 || !Uri.TryCreate(url, UriKind.Absolute, out var address) ||
            address.Host.Length == 0 || address.Scheme.Length != schemeEnd)
            return false;

        var authority = url.AsSpan(schemeEnd + 3);
        var end = authority.IndexOfAny('/', '?', '#');
        if (end >= 0) authority = authority[..end];
        var colon = authority.LastIndexOf(':');
        // Ignore colons inside IPv6 literals and URL credentials. Uri.Port would also infer ports for FTP and other schemes.
        if (colon > Math.Max(authority.LastIndexOf(']'), authority.LastIndexOf('@')))
        {
            if (!int.TryParse(authority[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port))
                return false;
        }
        else
        {
            port = address.Scheme switch { "http" => 80, "https" => 443, _ => 0 };
        }

        host = address.IdnHost;
        return port is > 0 and <= 65535;
    }

    internal static async Task<bool> CanConnectAsync(string host, int port, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, timeout.Token);
            var reachable = await ConnectAddressesAsync(addresses, port, timeout);
            token.ThrowIfCancellationRequested();
            return reachable;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
        catch (SocketException)
        {
            token.ThrowIfCancellationRequested();
            return false;
        }
    }

    private static async Task<bool> ConnectAddressesAsync(IPAddress[] addresses, int port, CancellationTokenSource timeout)
    {
        if (addresses.Length == 0) return false;
        var family = addresses[0].AddressFamily;
        var primary = ConnectFamilyAsync(addresses.Where(address => address.AddressFamily == family).ToArray(), port, timeout.Token);
        var alternateAddresses = addresses.Where(address => address.AddressFamily != family).ToArray();
        if (alternateAddresses.Length == 0) return await primary;

        // A stalled IPv6 connection cannot consume all the time available for the IPv4 fallback, or vice versa.
        var delay = Task.Delay(TimeSpan.FromMilliseconds(300), timeout.Token);
        if (await Task.WhenAny(primary, delay) == primary && await primary) return true;

        var alternate = ConnectFamilyAsync(alternateAddresses, port, timeout.Token);
        var first = await Task.WhenAny(primary, alternate);
        var other = first == primary ? alternate : primary;
        if (!await first) return await other;
        await timeout.CancelAsync();
        await other;
        return true;
    }

    private static async Task<bool> ConnectFamilyAsync(IPAddress[] addresses, int port, CancellationToken token)
    {
        try
        {
            using var client = new TcpClient(addresses[0].AddressFamily);
            await client.ConnectAsync(addresses, port, token);
            return true;
        }
        catch (SocketException) { return false; }
        catch (OperationCanceledException) { return false; }
    }
}
