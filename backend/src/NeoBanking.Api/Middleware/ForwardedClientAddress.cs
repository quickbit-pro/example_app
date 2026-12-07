using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace NeoBanking.Api.Middleware;

/// <summary>
/// Resolves the client address from forwarded headers only when the direct
/// peer is a proxy this API trusts. A header sent by anyone else is ignored,
/// so a caller cannot choose the address recorded for KYC or audit.
/// </summary>
/// <remarks>
/// Loopback is always trusted (nginx runs on the same host). Further proxies
/// can be listed under <see cref="TrustedProxiesKey"/> as IP addresses or
/// CIDR ranges; the code default is loopback only.
/// </remarks>
public static class ForwardedClientAddress
{
    public const string TrustedProxiesKey = "ClientAddress:TrustedProxies";

    public static string? Resolve(HttpContext context) =>
        Resolve(context, ConfiguredProxies(context.RequestServices));

    public static string? Resolve(HttpContext context, IReadOnlyCollection<IPNetwork> trustedProxies)
    {
        var peer = Normalize(context.Connection.RemoteIpAddress);
        if (peer is null)
        {
            return null;
        }

        if (!IsTrusted(peer, trustedProxies))
        {
            return peer.ToString();
        }

        // Walk X-Forwarded-For from the right: each trusted hop appended the
        // address it saw, so the first untrusted entry is the real client.
        // Anything to its left was written by that client and is ignored.
        var entries = context.Request.Headers["X-Forwarded-For"]
            .SelectMany(value => (value ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .ToArray();
        for (var index = entries.Length - 1; index >= 0; index--)
        {
            if (!TryParse(entries[index], out var hop))
            {
                return peer.ToString();
            }

            if (!IsTrusted(hop, trustedProxies))
            {
                return hop.ToString();
            }
        }

        if (entries.Length == 0 &&
            TryParse(context.Request.Headers["X-Real-IP"].ToString(), out var realIp) &&
            !IsTrusted(realIp, trustedProxies))
        {
            return realIp.ToString();
        }

        return peer.ToString();
    }

    public static IReadOnlyCollection<IPNetwork> ParseTrustedProxies(IEnumerable<string?>? values)
    {
        var networks = new List<IPNetwork>();
        foreach (var value in values ?? [])
        {
            var text = value?.Trim();
            if (string.IsNullOrEmpty(text))
            {
                continue;
            }

            if (IPNetwork.TryParse(text, out var network))
            {
                networks.Add(network);
            }
            else if (IPAddress.TryParse(text, out var address))
            {
                address = Normalize(address)!;
                networks.Add(new IPNetwork(address, address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128));
            }
        }

        return networks;
    }

    private static IReadOnlyCollection<IPNetwork> ConfiguredProxies(IServiceProvider? services)
    {
        var configuration = services?.GetService<IConfiguration>();
        if (configuration is null)
        {
            return [];
        }

        var section = configuration.GetSection(TrustedProxiesKey);
        var values = section.GetChildren().Select(child => child.Value).ToList();
        if (values.Count == 0 && !string.IsNullOrWhiteSpace(section.Value))
        {
            // Also accept a comma-separated string (environment variables).
            values = section.Value.Split(',').Select(v => (string?)v).ToList();
        }

        return ParseTrustedProxies(values);
    }

    private static bool IsTrusted(IPAddress address, IReadOnlyCollection<IPNetwork> trustedProxies) =>
        IPAddress.IsLoopback(address) || trustedProxies.Any(network => network.Contains(address));

    private static bool TryParse(string? value, out IPAddress address)
    {
        address = IPAddress.None;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        if (IPAddress.TryParse(value, out var parsed) || (IPEndPoint.TryParse(value, out var endpoint) && (parsed = endpoint.Address) is not null))
        {
            address = Normalize(parsed)!;
            return true;
        }

        return false;
    }

    private static IPAddress? Normalize(IPAddress? address) =>
        address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address;
}
