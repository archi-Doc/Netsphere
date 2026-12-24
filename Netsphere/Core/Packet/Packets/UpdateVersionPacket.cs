// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere.Crypto;
using Netsphere.Packet;
using Netsphere.Version;

namespace Netsphere.Relay;

/// <summary>
/// Requests an update using signed version information.
/// </summary>
[TinyhandObject]
public sealed partial class UpdateVersionPacket : IPacket
{
    /// <inheritdoc/>
    public static PacketType PacketType => PacketType.UpdateVersion;

    /// <summary>
    /// Initializes a new instance of the <see cref="UpdateVersionPacket"/> class.
    /// </summary>
    public UpdateVersionPacket()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="UpdateVersionPacket"/> class. It has the specified token.
    /// </summary>
    /// <param name="token">The signed version information.</param>
    public UpdateVersionPacket(CertificateToken<VersionInfo> token)
    {
        this.Token = token;
    }

    /// <summary>
    /// Gets or sets the signed version information.
    /// </summary>
    [Key(0)]
    public CertificateToken<VersionInfo>? Token { get; set; }
}

/// <summary>
/// Contains the result of a version update request.
/// </summary>
[TinyhandObject]
public sealed partial class UpdateVersionResponse : IPacket
{
    /// <inheritdoc/>
    public static PacketType PacketType => PacketType.UpdateVersionResponse;

    /// <summary>
    /// Initializes a new instance of the <see cref="UpdateVersionResponse"/> class.
    /// </summary>
    public UpdateVersionResponse()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="UpdateVersionResponse"/> class. It has the specified result.
    /// </summary>
    /// <param name="result">The result.</param>
    public UpdateVersionResponse(UpdateVersionResult result)
    {
        this.Result = result;
    }

    /// <summary>
    /// Gets or sets the result.
    /// </summary>
    [Key(0)]
    public UpdateVersionResult Result { get; set; }
}
