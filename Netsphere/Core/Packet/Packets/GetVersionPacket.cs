// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere.Crypto;
using Netsphere.Packet;
using Netsphere.Version;

namespace Netsphere.Relay;

/// <summary>
/// Requests version information for a specified version kind.
/// </summary>
[TinyhandObject]
public sealed partial class GetVersionPacket : IPacket
{
    /// <inheritdoc/>
    public static PacketType PacketType => PacketType.GetVersion;

    /// <summary>
    /// Initializes a new instance of the <see cref="GetVersionPacket"/> class.
    /// </summary>
    public GetVersionPacket()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="GetVersionPacket"/> class. It requests the specified kind.
    /// </summary>
    /// <param name="versionKind">The kind of version information.</param>
    public GetVersionPacket(VersionInfo.Kind versionKind)
    {
        this.VersionKind = versionKind;
    }

    /// <summary>
    /// Gets or sets the kind of version information.
    /// </summary>
    [Key(0)]
    public VersionInfo.Kind VersionKind { get; set; }
}

/// <summary>
/// Returns signed version information.
/// </summary>
[TinyhandObject]
public sealed partial class GetVersionResponse : IPacket
{
    /// <inheritdoc/>
    public static PacketType PacketType => PacketType.GetVersionResponse;

    /// <summary>
    /// Initializes a new instance of the <see cref="GetVersionResponse"/> class.
    /// </summary>
    public GetVersionResponse()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="GetVersionResponse"/> class. It has the specified token.
    /// </summary>
    /// <param name="token">The signed version information.</param>
    public GetVersionResponse(CertificateToken<VersionInfo> token)
    {
        this.Token = token;
    }

    /// <summary>
    /// Gets or sets the signed version information. Verify the signature and the public key before using it.
    /// </summary>
    [Key(0)]
    public CertificateToken<VersionInfo>? Token { get; set; }
}
