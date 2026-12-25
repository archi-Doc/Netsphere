// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Net.Sockets;

namespace Netsphere.Core;

/// <summary>
/// Converts between <see cref="IPEndPoint"/> and <see cref="SocketAddress"/>. The objects of recent peers are reused,
/// so that sending and receiving packets does not allocate memory. Not thread-safe.
/// </summary>
internal sealed class SocketAddressCache
{
    private const int NumberOfEntries = 4_096; // Power of two. Two peers that share an entry replace each other, so the table is much larger than the number of peers of a busy node.

    private static readonly IPEndPoint AnyIpv4 = new(IPAddress.Any, 0);
    private static readonly IPEndPoint AnyIpv6 = new(IPAddress.IPv6Any, 0);

    private readonly (IPEndPoint? EndPoint, SocketAddress? SocketAddress)[] entries = new (IPEndPoint?, SocketAddress?)[NumberOfEntries];

    /// <summary>
    /// Gets the endpoint that a socket address represents.
    /// </summary>
    /// <param name="socketAddress">The IPv4 or IPv6 socket address. It is copied if necessary, and may be reused by the caller.</param>
    /// <returns>The endpoint. It is shared, and must not be modified.</returns>
    public IPEndPoint GetEndPoint(SocketAddress socketAddress)
    {
        ref var entry = ref this.entries[socketAddress.GetHashCode() & (NumberOfEntries - 1)];
        if (!socketAddress.Equals(entry.SocketAddress))
        {
            var copy = new SocketAddress(socketAddress.Family, socketAddress.Size);
            socketAddress.Buffer.Span.Slice(0, socketAddress.Size).CopyTo(copy.Buffer.Span);
            var factory = socketAddress.Family == AddressFamily.InterNetwork ? AnyIpv4 : AnyIpv6;
            entry = ((IPEndPoint)factory.Create(copy), copy);
        }

        return entry.EndPoint!;
    }

    /// <summary>
    /// Gets the socket address of an endpoint.
    /// </summary>
    /// <param name="endPoint">The endpoint. It is kept, and must not be modified afterward.</param>
    /// <returns>The socket address. It is shared, and must not be modified.</returns>
    public SocketAddress GetSocketAddress(IPEndPoint endPoint)
    {
        ref var entry = ref this.entries[endPoint.GetHashCode() & (NumberOfEntries - 1)];
        if (!endPoint.Equals(entry.EndPoint))
        {
            entry = (endPoint, endPoint.Serialize());
        }

        return entry.SocketAddress!;
    }
}
