// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Relay;

/// <summary>
/// Configures a relay's outer endpoint and encryption material.
/// </summary>
[TinyhandObject(ReservedKeyCount = 2)]
public partial class SetupRelayBlock
{
    /// <summary>
    /// The id of this block request.
    /// </summary>
    public const ulong DataId = 0xD9BB_F628_2326_43CA;

    /// <summary>
    /// Initializes a new instance of the <see cref="SetupRelayBlock"/> class. It is used by the deserializer.
    /// </summary>
    public SetupRelayBlock()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SetupRelayBlock"/> class. It has the specified values.
    /// </summary>
    /// <param name="outerEndpoint">The endpoint of the next relay.</param>
    /// <param name="outerKeyAndNonce">The key material of the next relay.</param>
    public SetupRelayBlock(NetEndpoint outerEndpoint, byte[] outerKeyAndNonce)
    {
        this.OuterEndpoint = outerEndpoint;
        this.OuterKeyAndNonce = outerKeyAndNonce;
    }

    /// <summary>
    /// Gets or sets the endpoint of the next relay.
    /// </summary>
    [Key(0)]
    public NetEndpoint OuterEndpoint { get; set; }

    /// <summary>
    /// Gets or sets the key material of the next relay.
    /// </summary>
    [Key(1)]
    public byte[] OuterKeyAndNonce { get; set; } = [];
}

/// <summary>
/// Contains the result of configuring a relay.
/// </summary>
[TinyhandObject]
public partial class SetupRelayResponse
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SetupRelayResponse"/> class. It is used by the deserializer.
    /// </summary>
    public SetupRelayResponse()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SetupRelayResponse"/> class. It has the specified result.
    /// </summary>
    /// <param name="result">The result.</param>
    public SetupRelayResponse(RelayResult result)
    {
        this.Result = result;
    }

    /// <summary>
    /// Gets or sets the result.
    /// </summary>
    [Key(0)]
    public RelayResult Result { get; protected set; }
}
