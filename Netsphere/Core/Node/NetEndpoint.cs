// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Netsphere;

/// <summary>
/// Represents the IP endpoint to which packets are sent, and an optional relay id. The terminal selects it from a <see cref="NetAddress"/>.
/// </summary>
[TinyhandObject]
public readonly partial record struct NetEndpoint : IEquatable<NetEndpoint>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="NetEndpoint"/> struct. It has the specified values.
    /// </summary>
    /// <param name="relayId">The relay id, or zero.</param>
    /// <param name="endPoint">The IP endpoint.</param>
    public NetEndpoint(RelayId relayId, IPEndPoint? endPoint)
    {
        this.EndPoint = endPoint;
        this.RelayId = relayId;
    }

    /// <summary>
    /// The relay id, or zero if the endpoint is not a relay.
    /// </summary>
    [Key(0)]
    public readonly RelayId RelayId;

    /// <summary>
    /// The IP endpoint, or <see langword="null"/> if this instance is not valid.
    /// </summary>
    [Key(1)]
    public readonly IPEndPoint? EndPoint;

    /// <summary>
    /// Gets a value indicating whether an IP endpoint is set.
    /// </summary>
    [MemberNotNullWhen(true, nameof(EndPoint))]
    public bool IsValid
        => this.EndPoint is not null;

    /*public NetAddress ToNetAddress()
        => new NetAddress(this.EndPoint.Address, (ushort)this.EndPoint.Port);*/

    /// <summary>
    /// Determines whether the endpoint has a loopback, private, shared, or link-local address.
    /// </summary>
    /// <returns><see langword="true"/> if the node is on this computer or in a local network.</returns>
    public bool IsPrivateOrLocalLoopbackAddress()
        => this.EndPoint is not null &&
        new NetAddress(this.EndPoint.Address, (ushort)this.EndPoint.Port).IsPrivateOrLocalLoopbackAddress();

    /// <summary>
    /// Determines whether the IP endpoints are equal. The relay ids are ignored.
    /// </summary>
    /// <param name="endpoint">The endpoint to compare.</param>
    /// <returns><see langword="true"/> if the IP endpoints are equal.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool EndPointEquals(NetEndpoint endpoint)
    {
        if (this.EndPoint is null)
        {
            return endpoint.EndPoint is null;
        }
        else
        {
            return this.EndPoint.Equals(endpoint.EndPoint);
        }
    }

    /// <summary>
    /// Determines whether the relay ids and the IP endpoints are equal.
    /// </summary>
    /// <param name="endPoint">The endpoint to compare.</param>
    /// <returns><see langword="true"/> if both are equal.</returns>
    public bool Equals(NetEndpoint endPoint)
    {
        if (this.RelayId != endPoint.RelayId)
        {
            return false;
        }

        if (this.EndPoint is null)
        {
            return endPoint.EndPoint is null;
        }

        return this.EndPoint.Equals(endPoint.EndPoint);
    }

    /// <inheritdoc/>
    public override int GetHashCode()
        => HashCode.Combine(this.RelayId, this.EndPoint);

    /// <inheritdoc/>
    public override string ToString()
        => this.IsValid ? $"{this.RelayId.ToString()}{NetAddress.RelayIdSeparator}{this.EndPoint?.ToString()}" : string.Empty;
}
