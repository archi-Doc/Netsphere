// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Stats;

/// <summary>
/// Queries public-address services for the node's external IP addresses.
/// </summary>
public static class NetStatsHelper
{
    private const string IcanhazipUriIPv4 = "http://ipv4.icanhazip.com";
    private const string IcanhazipUriIPv6 = "http://icanhazip.com"; // "http://ipv6.icanhazip.com"
    private const string DynDnsUri = "http://checkip.dyndns.org";
    private static readonly TimeSpan GetTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Asks external web services (icanhazip.com) for the public addresses of this computer.
    /// </summary>
    /// <param name="port">The port of the returned address.</param>
    /// <param name="cancellationToken">Cancels the queries.</param>
    /// <returns>The address. It is not valid if all queries failed or took more than a second.</returns>
    public static async Task<NetAddress> GetOwnAddress(ushort port, CancellationToken cancellationToken = default)
    {
        var tasks = new Task<AddressQueryResult>[]
        {
            NetStatsHelper.GetIcanhazipIPv4(cancellationToken),
            NetStatsHelper.GetIcanhazipIPv6(cancellationToken),
        };

        var results = await Task.WhenAll(tasks);
        IPAddress? ipv4 = default;
        IPAddress? ipv6 = default;
        foreach (var x in results)
        {
            if (x.Address is not null)
            {
                if (x.IsValidIpv6)
                {
                    ipv6 ??= x.Address;
                }
                else
                {
                    ipv4 ??= x.Address;
                }
            }
        }

        return new NetAddress(ipv4, ipv6, port);
    }

    /// <summary>
    /// Asks icanhazip.com for the public IPv4 address of this computer.
    /// </summary>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The result. Its address is <see langword="null"/> if the query failed or took more than a second.</returns>
    public static async Task<AddressQueryResult> GetIcanhazipIPv4(CancellationToken cancellationToken = default)
    {
        try
        {
            using (var httpClient = new HttpClient())
            {
                var result = await httpClient.GetStringAsync(IcanhazipUriIPv4, cancellationToken).WaitAsync(GetTimeout).ConfigureAwait(false);
                var ipString = result.Trim(); // Removes the trailing line break.
                IPAddress.TryParse(ipString, out var ipAddress);
                return new(IcanhazipUriIPv4, ipAddress);
            }
        }
        catch
        {
            return new(IcanhazipUriIPv4, default);
        }
    }

    /// <summary>
    /// Asks icanhazip.com for the public IPv6 address of this computer.
    /// </summary>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The result. Its address is an IPv4 address if there is no IPv6 connection, and <see langword="null"/> if the query failed or took more than a second.</returns>
    public static async Task<AddressQueryResult> GetIcanhazipIPv6(CancellationToken cancellationToken = default)
    {
        try
        {
            using (var httpClient = new HttpClient())
            {
                // httpClient.DefaultRequestHeaders.Add("Cache-Control", "no-cache");
                var result = await httpClient.GetStringAsync(IcanhazipUriIPv6, cancellationToken).WaitAsync(GetTimeout).ConfigureAwait(false);
                var ipString = result.Trim(); // Removes the trailing line break.
                IPAddress.TryParse(ipString, out var ipAddress);
                return new(IcanhazipUriIPv6, ipAddress);
            }
        }
        catch
        {
            return new(IcanhazipUriIPv6, default);
        }
    }

    /// <summary>
    /// Asks checkip.dyndns.org for the public IPv4 address of this computer.
    /// </summary>
    /// <param name="cancellationToken">Cancels the query.</param>
    /// <returns>The result. Its address is <see langword="null"/> if the query failed or took more than a second.</returns>
    public static async Task<AddressQueryResult> GetDynDns(CancellationToken cancellationToken = default)
    {
        try
        {
            using (var httpClient = new HttpClient())
            {
                var result = await httpClient.GetStringAsync(DynDnsUri, cancellationToken).WaitAsync(GetTimeout).ConfigureAwait(false);

                var start = result.IndexOf(':');
                if (start < 0)
                {
                    return default;
                }

                var end = result.IndexOf('<', start + 1);
                if (end < 0)
                {
                    return default;
                }

                var ipString = result.Substring(start + 1, end - start - 1).Trim();
                IPAddress.TryParse(ipString, out var ipAddress);
                return new(DynDnsUri, ipAddress);
            }
        }
        catch
        {
            return default;
        }
    }
}
