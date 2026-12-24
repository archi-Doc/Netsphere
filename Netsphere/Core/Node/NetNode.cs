// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics.CodeAnalysis;
using Netsphere.Crypto;

namespace Netsphere;

/// <summary>
/// Identifies a node by its address and its public key, which <see cref="NetTerminal.Connect"/> requires.
/// </summary>
/// <remarks>
/// Text form: the address followed by the public key, for example <c>127.0.0.1:1981(e!...)</c>.<br/>
/// The connection is only as trustworthy as the source of the public key, so distribute the text form through a trusted channel.
/// </remarks>
[TinyhandObject(ReservedKeyCount = 2)]
public partial class NetNode : IStringConvertible<NetNode>, IValidatable, IEquatable<NetNode>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="NetNode"/> class. It is not valid until it is deserialized.
    /// </summary>
    public NetNode()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="NetNode"/> class. It has the specified address and key.
    /// </summary>
    /// <param name="address">The address.</param>
    /// <param name="publicKey">The public key of the node (<see cref="NetBase.NodePublicKey"/>).</param>
    public NetNode(NetAddress address, EncryptionPublicKey publicKey)
    {
        this.Address = address;
        this.PublicKey = publicKey;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="NetNode"/> class. It has the specified endpoint and key.
    /// </summary>
    /// <param name="endPoint">The endpoint.</param>
    /// <param name="publicKey">The public key of the node (<see cref="NetBase.NodePublicKey"/>).</param>
    public NetNode(in NetEndpoint endPoint, EncryptionPublicKey publicKey)
    {
        this.Address = new(endPoint);
        this.PublicKey = publicKey;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="NetNode"/> class. It is a copy of another node.
    /// </summary>
    /// <param name="netNode">The node to copy.</param>
    public NetNode(NetNode netNode)
    {
        this.Address = netNode.Address;
        this.PublicKey = netNode.PublicKey;
    }

    /// <summary>
    /// Gets or sets the address of the node.
    /// </summary>
    [Key(0)]
    public NetAddress Address { get; protected set; }

    /// <summary>
    /// Gets or sets the public key, which proves the identity of the node when a connection is established.
    /// </summary>
    [Key(1)]
    public EncryptionPublicKey PublicKey { get; protected set; }

    /// <summary>
    /// Gets a value indicating whether an address, a port, and a public key are set.
    /// </summary>
    public bool IsValid
        => this.Address.IsValid && this.PublicKey.IsValid;

    /// <summary>
    /// Creates a node on this computer (127.0.0.1).
    /// </summary>
    /// <param name="port">The UDP port.</param>
    /// <param name="encryptionPublicKey">The public key as text, for example <c>(e!...)</c>.</param>
    /// <returns>The node. <see cref="IsValid"/> is <see langword="false"/> if the public key could not be parsed.</returns>
    public static NetNode Loopback(ushort port, string encryptionPublicKey)
    {
        var netAddress = new NetAddress(IPAddress.Loopback, port);
        EncryptionPublicKey.TryParse(encryptionPublicKey, out var publicKey, out _);
        return new(netAddress, publicKey);
    }

    /// <summary>
    /// Parses a public node given by a user, and logs an error on failure.
    /// </summary>
    /// <param name="logger">The logger, or <see langword="null"/>.</param>
    /// <param name="source">The text, or <c>alt</c> for <see cref="Alternative.NetNode"/>.</param>
    /// <param name="node">The node.</param>
    /// <returns><see langword="true"/> if the text is valid and <see cref="NetAddress.Validate()"/> accepts the address. Loopback and private addresses are rejected; use <see cref="TryParse(ReadOnlySpan{char}, out NetNode, out int, IConversionOptions)"/> for them.</returns>
    public static bool TryParseNetNode(ILogger? logger, ReadOnlySpan<char> source, [MaybeNullWhen(false)] out NetNode node)
    {
        node = default;
        if (source.SequenceEqual(Alternative.ShortName.AsSpan()))
        {
            node = Alternative.NetNode;
            return true;
        }
        else
        {
            if (!NetNode.TryParse(source, out var address, out _))
            {
                logger?.GetWriter(LogLevel.Error)?.Write($"Could not parse: {source}");
                return false;
            }

            if (!address.Address.Validate())
            {
                logger?.GetWriter(LogLevel.Error)?.Write($"Invalid address: {source}");
                return false;
            }

            node = address;
            return true;
        }
    }

    /// <summary>
    /// Parses a node, or <c>alt</c> for <see cref="Alternative.NetNode"/>.
    /// </summary>
    /// <param name="source">The text.</param>
    /// <param name="instance">The node.</param>
    /// <param name="read">The number of characters that were read.</param>
    /// <param name="conversionOptions">Not used.</param>
    /// <returns><see langword="true"/> if the text is valid.</returns>
    public static bool TryParseWithAlternative(ReadOnlySpan<char> source, [MaybeNullWhen(false)] out NetNode instance, out int read, IConversionOptions? conversionOptions = default)
    {
        if (source.SequenceEqual(Alternative.ShortName.AsSpan()))
        {
            instance = Alternative.NetNode;
            read = source.Length;
            return true;
        }

        return TryParse(source, out instance, out read, conversionOptions);
    }

    /// <summary>
    /// Parses the text form of a node, which <see cref="ToString()"/> creates.
    /// </summary>
    /// <param name="source">The address followed by the public key, for example <c>127.0.0.1:1981(e!...)</c>.</param>
    /// <param name="instance">The node.</param>
    /// <param name="charsRead">The number of characters that were read.</param>
    /// <param name="conversionOptions">Not used.</param>
    /// <returns><see langword="true"/> if the text is valid.</returns>
    public static bool TryParse(ReadOnlySpan<char> source, [MaybeNullWhen(false)] out NetNode instance, out int charsRead, IConversionOptions? conversionOptions = default)
    {// Ip address (public key)
        source = source.Trim();
        instance = default;
        charsRead = 0;

        var index = source.IndexOf('(');
        if (index < 0)
        {
            return false;
        }

        var index2 = source.IndexOf(')');
        if (index2 < index)
        {
            return false;
        }

        var sourceAddress = source.Slice(0, index);
        var sourcePublicKey = source.Slice(index, index2 - index + 1);

        if (!NetAddress.TryParse(sourceAddress, out var address, out var addressRead) ||
            addressRead != sourceAddress.Trim().Length)
        {
            return false;
        }

        if (!EncryptionPublicKey.TryParse(sourcePublicKey, out var publicKey, out _))
        {
            return false;
        }

        instance = new(address, publicKey);
        charsRead = index2 + 1;
        return true;
    }

    /// <summary>
    /// Gets the maximum length of the text form.
    /// </summary>
    public static int MaxStringLength
        => NetAddress.MaxStringLength + SeedKey.MaxStringLength + 2;

    /// <summary>
    /// Gets the exact length of the text form.
    /// </summary>
    /// <returns>The number of characters.</returns>
    public int GetStringLength()
        => this.Address.GetStringLength() + this.PublicKey.GetStringLength();

    /// <summary>
    /// Writes the text form of the node.
    /// </summary>
    /// <param name="destination">The destination.</param>
    /// <param name="charsWritten">The number of characters written.</param>
    /// <param name="conversionOptions">Not used.</param>
    /// <returns><see langword="false"/> if the destination is too short.</returns>
    public bool TryFormat(Span<char> destination, out int charsWritten, IConversionOptions? conversionOptions = default)
    {
        var span = destination;
        charsWritten = 0;
        if (!this.Address.TryFormat(span, out charsWritten))
        {
            return false;
        }
        else
        {
            span = span.Slice(charsWritten);
        }

        if (!this.PublicKey.TryFormat(span, out charsWritten))
        {
            return false;
        }
        else
        {
            span = span.Slice(charsWritten);
        }

        charsWritten = destination.Length - span.Length;
        return true;
    }

    /// <summary>
    /// Determines whether the address is public and the key is usable. See <see cref="NetAddress.Validate()"/>.
    /// </summary>
    /// <returns><see langword="true"/> if the node can be shared with other nodes on the internet.</returns>
    public bool Validate()
        => this.Address.Validate() && this.PublicKey.Validate();

    /// <summary>
    /// Gets the text form, which <see cref="TryParse(ReadOnlySpan{char}, out NetNode, out int, IConversionOptions)"/> can read.
    /// </summary>
    /// <returns>The text form.</returns>
    public override string ToString()
    {
        Span<char> span = stackalloc char[MaxStringLength];
        return this.TryFormat(span, out var written) ? span.Slice(0, written).ToString() : string.Empty;
    }

    /// <summary>
    /// Determines whether the addresses and the public keys are equal.
    /// </summary>
    /// <param name="other">The node to compare.</param>
    /// <returns><see langword="true"/> if both are equal.</returns>
    public bool Equals(NetNode? other)
    {
        if (other is null)
        {
            return false;
        }

        return this.Address.Equals(other.Address) &&
            this.PublicKey.Equals(other.PublicKey);
    }

    /// <inheritdoc/>
    public override bool Equals(object? obj)
        => this.Equals(obj as NetNode); // Consistent with GetHashCode and IEquatable (e.g., for non-generic collections and object.Equals).

    /// <inheritdoc/>
    public override int GetHashCode()
        => HashCode.Combine(this.Address, this.PublicKey);
}
