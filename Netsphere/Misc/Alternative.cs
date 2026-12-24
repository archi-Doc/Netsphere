// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere.Crypto;

namespace Netsphere;

/// <summary>
/// Provides the address and keys of the diagnostic terminal, which lets a process connect to itself.
/// </summary>
/// <remarks>Set <see cref="NetOptions.EnableAlternative"/>, and connect to <see cref="NetNode"/>. The UDP port is fixed, so only one process on a computer can use it. It is intended for tests.</remarks>
public static class Alternative
{
    /// <summary>
    /// The long name of the diagnostic terminal, accepted by <see cref="NetAddress.TryParse(ILogger, string, out NetAddress)"/>.
    /// </summary>
    public const string Name = "alternative";

    /// <summary>
    /// The short name of the diagnostic terminal, accepted by <see cref="NetNode.TryParseNetNode(ILogger, ReadOnlySpan{char}, out NetNode)"/>.
    /// </summary>
    public const string ShortName = "alt";

    /// <summary>
    /// The UDP port of the diagnostic terminal. Only one process on a computer can use it.
    /// </summary>
    public const ushort Port = 49151;

    static Alternative()
    {
        SeedKey = SeedKey.NewSignature();
        PublicKey = SeedKey.GetEncryptionPublicKey();
        NetAddress = new(IPAddress.Loopback, Port);
        NetNode = new(NetAddress, PublicKey);
    }

    /// <summary>
    /// The secret key of the diagnostic terminal, which is created at each start of the process.
    /// </summary>
    public static readonly SeedKey SeedKey;

    /// <summary>
    /// The public key of the diagnostic terminal.
    /// </summary>
    public static readonly EncryptionPublicKey PublicKey;

    /// <summary>
    /// The loopback address of the diagnostic terminal.
    /// </summary>
    public static readonly NetAddress NetAddress;

    /// <summary>
    /// The address and public key of the diagnostic terminal, for connections within the same process.
    /// </summary>
    public static readonly NetNode NetNode;
}
