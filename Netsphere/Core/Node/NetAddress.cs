// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Netsphere;

/// <summary>
/// Represents the address of a node: an IPv4 address, an IPv6 address, or both with the same port, and an optional relay id.
/// </summary>
/// <remarks>Text forms: <c>192.0.2.1:1981</c>, <c>[2001:db8::1]:1981</c>, <c>192.0.2.1:1981[2001:db8::1]:1981</c>, and with a relay id <c>123&amp;192.0.2.1:1981</c>.</remarks>
[TinyhandObject]
public readonly partial record struct NetAddress : IStringConvertible<NetAddress>, IValidatable // , IEquatable<NetAddress>
{
    // 24 bytes. IEquatable<NetAddress> -> record struct

    /// <summary>
    /// The character that separates the relay id from the address in the text form.
    /// </summary>
    public const char RelayIdSeparator = '&';

    /// <summary>
    /// Represents the relay itself instead of an address behind it. It is used for packets that are addressed to a relay of a circuit.
    /// </summary>
    public static readonly NetAddress Relay = new(0, 0, 0, 1);

    /// <summary>
    /// Gets or sets a value indicating whether <see cref="Validate()"/> also accepts private and other non-public addresses. Use it only for tests. The setting affects the whole process.
    /// </summary>
    public static bool SkipValidation { get; set; }

    /// <summary>
    /// Determines whether an IP address is a public unicast address.
    /// </summary>
    /// <param name="ipAddress">The IP address.</param>
    /// <returns><see langword="false"/> for loopback, private, shared (100.64.0.0/10), link-local, multicast, reserved, and documentation addresses.</returns>
    public static bool Validate(IPAddress ipAddress)
    {
        Span<byte> span = stackalloc byte[16];

        if (ipAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            if (ipAddress.TryWriteBytes(span, out _))
            {
                var address6A = BitConverter.ToUInt64(span);
                span = span.Slice(sizeof(ulong));
                var address6B = BitConverter.ToUInt64(span);
                return Validate6(address6A, address6B);
            }
        }
        else
        {
            if (ipAddress.TryWriteBytes(span, out _))
            {
                var address4 = BitConverter.ToUInt32(span);
                return Validate4(address4);
            }
        }

        return false;
    }

    /// <summary>
    /// The outer relay id of the relay at this address, or zero if the address does not point to a relay.
    /// </summary>
    [Key(0)]
    public readonly RelayId RelayId; // 2 bytes

    /// <summary>
    /// The UDP port, shared by both address families.
    /// </summary>
    [Key(1)]
    public readonly ushort Port; // 2 bytes

    /// <summary>
    /// The IPv4 address in network byte order, or zero.
    /// </summary>
    [Key(2)]
    public readonly uint Address4; // 4 bytes

    /// <summary>
    /// The first half of the IPv6 address in network byte order.
    /// </summary>
    [Key(3)]
    public readonly ulong Address6A; // 8 bytes

    /// <summary>
    /// The second half of the IPv6 address in network byte order.
    /// </summary>
    [Key(4)]
    public readonly ulong Address6B; // 8 bytes

    private const int EndPointCacheBits = 8; // 256 endpoints per address family. Two addresses that share a slot replace each other.

    // The endpoints that TryCreateIpv4() and TryCreateIpv6() created last, at the index that is computed from the address and the port.
    // An endpoint is stored after it is complete and never modified afterward, so every thread can use it without a lock.
    private static readonly IPEndPoint?[] Ipv4EndPointCache = new IPEndPoint?[1 << EndPointCacheBits];
    private static readonly IPEndPoint?[] Ipv6EndPointCache = new IPEndPoint?[1 << EndPointCacheBits];

    /// <summary>
    /// Initializes a new instance of the <see cref="NetAddress"/> struct. It has the specified values.
    /// </summary>
    /// <param name="relayId">The relay id, or zero.</param>
    /// <param name="address4">The IPv4 address, or zero.</param>
    /// <param name="address6a">The first half of the IPv6 address, or zero.</param>
    /// <param name="address6b">The second half of the IPv6 address, or zero.</param>
    /// <param name="port">The UDP port.</param>
    public NetAddress(RelayId relayId, uint address4, ulong address6a, ulong address6b, ushort port)
    {
        this.RelayId = relayId;
        this.Port = port;
        this.Address4 = address4;
        this.Address6A = address6a;
        this.Address6B = address6b;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="NetAddress"/> struct. It has the specified values and no relay id.
    /// </summary>
    /// <param name="address4">The IPv4 address, or zero.</param>
    /// <param name="address6a">The first half of the IPv6 address, or zero.</param>
    /// <param name="address6b">The second half of the IPv6 address, or zero.</param>
    /// <param name="port">The UDP port.</param>
    public NetAddress(uint address4, ulong address6a, ulong address6b, ushort port)
    {
        this.Port = port;
        this.Address4 = address4;
        this.Address6A = address6a;
        this.Address6B = address6b;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="NetAddress"/> struct. It is a copy with another port.
    /// </summary>
    /// <param name="original">The address to copy.</param>
    /// <param name="port">The UDP port.</param>
    public NetAddress(NetAddress original, ushort port)
    {
        this.RelayId = original.RelayId;
        this.Port = port;
        this.Address4 = original.Address4;
        this.Address6A = original.Address6A;
        this.Address6B = original.Address6B;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="NetAddress"/> struct. It is a copy with another relay id.
    /// </summary>
    /// <param name="relayId">The relay id.</param>
    /// <param name="original">The address to copy.</param>
    public NetAddress(RelayId relayId, NetAddress original)
    {
        this.RelayId = relayId;
        this.Port = original.Port;
        this.Address4 = original.Address4;
        this.Address6A = original.Address6A;
        this.Address6B = original.Address6B;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="NetAddress"/> struct. It is created from an endpoint.
    /// </summary>
    /// <param name="endpoint">The endpoint. An IPv4-mapped IPv6 address becomes an IPv4 address.</param>
    public NetAddress(NetEndpoint endpoint)
    {
        if (endpoint.EndPoint is not null)
        {
            Span<byte> span = stackalloc byte[16];

            this.RelayId = endpoint.RelayId;
            this.Port = (ushort)endpoint.EndPoint.Port;
            if (endpoint.EndPoint.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                if (endpoint.EndPoint.Address.TryWriteBytes(span, out _))
                {
                    this.Address6A = BitConverter.ToUInt64(span);
                    span = span.Slice(sizeof(ulong));
                    this.Address6B = BitConverter.ToUInt64(span);
                }
            }
            else
            {
                if (endpoint.EndPoint.Address.TryWriteBytes(span, out _))
                {
                    this.Address4 = BitConverter.ToUInt32(span);
                }
            }
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="NetAddress"/> struct. It has one IP address.
    /// </summary>
    /// <param name="ipAddress">The IPv4 or IPv6 address, for example <see cref="IPAddress.Loopback"/>.</param>
    /// <param name="port">The UDP port.</param>
    public NetAddress(IPAddress ipAddress, ushort port)
    {
        Span<byte> span = stackalloc byte[16];

        this.Port = port;
        if (ipAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            if (ipAddress.TryWriteBytes(span, out _))
            {
                this.Address6A = BitConverter.ToUInt64(span);
                span = span.Slice(sizeof(ulong));
                this.Address6B = BitConverter.ToUInt64(span);
            }
        }
        else
        {
            if (ipAddress.TryWriteBytes(span, out _))
            {
                this.Address4 = BitConverter.ToUInt32(span);
            }
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="NetAddress"/> struct. It has an address for each family.
    /// </summary>
    /// <param name="addressIpv4">The IPv4 address, or <see langword="null"/>.</param>
    /// <param name="addressIpv6">The IPv6 address, or <see langword="null"/>.</param>
    /// <param name="port">The UDP port.</param>
    public NetAddress(IPAddress? addressIpv4, IPAddress? addressIpv6, ushort port)
    {
        if (addressIpv4 is not null && addressIpv4.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            throw new ArgumentException("An IPv4 address is required.", nameof(addressIpv4));
        }

        if (addressIpv6 is not null && addressIpv6.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            throw new ArgumentException("An IPv6 address is required.", nameof(addressIpv6));
        }

        Span<byte> span = stackalloc byte[16];

        if (addressIpv4 is not null &&
            addressIpv4.TryWriteBytes(span, out _))
        {
            this.Address4 = BitConverter.ToUInt32(span);
            this.Port = port;
        }

        if (addressIpv6 is not null &&
            addressIpv6.TryWriteBytes(span, out _))
        {
            this.Address6A = BitConverter.ToUInt64(span);
            span = span.Slice(sizeof(ulong));
            this.Address6B = BitConverter.ToUInt64(span);
            this.Port = port;
        }
    }

    /// <summary>
    /// Gets the maximum length of the text form.
    /// </summary>
    public static int MaxStringLength
        => (5 + 1) + (15 + 1 + 5) + (2 + 45 + 1 + 5); // RelayId:12345& IPv4:12345, [IPv6]:12345

    /// <summary>
    /// Parses the text form of an address.
    /// </summary>
    /// <param name="source">The text, for example <c>192.0.2.1:1981</c>, <c>[2001:db8::1]:1981</c>, or <c>192.0.2.1:1981[2001:db8::1]:1981</c>. A relay id is written as the prefix <c>123&amp;</c>. Host names are not supported.</param>
    /// <param name="instance">The address.</param>
    /// <returns><see langword="true"/> if the text is valid.</returns>
    public static bool TryParse(ReadOnlySpan<char> source, [MaybeNullWhen(false)] out NetAddress instance)
        => TryParse(source, out instance, out _);

    /// <summary>
    /// Parses the text form of an address.
    /// </summary>
    /// <param name="source">The text, for example <c>192.0.2.1:1981</c>, <c>[2001:db8::1]:1981</c>, or <c>192.0.2.1:1981[2001:db8::1]:1981</c>. A relay id is written as the prefix <c>123&amp;</c>. Host names are not supported.</param>
    /// <param name="instance">The address.</param>
    /// <param name="charsRead">The number of characters that were read.</param>
    /// <param name="conversionOptions">Not used.</param>
    /// <returns><see langword="true"/> if the text is valid.</returns>
    public static bool TryParse(ReadOnlySpan<char> source, [MaybeNullWhen(false)] out NetAddress instance, out int charsRead, IConversionOptions? conversionOptions = default)
    {// 1.2.3.4:55, []:55, 1.2.3.4:55[]:55
        ushort port = 0;
        uint address4 = 0;
        ulong address6a = 0;
        ulong address6b = 0;

        instance = default;
        charsRead = 0;

        source = source.Trim();
        if (source.Length == 0)
        {
            return false;
        }

        var initialLength = source.Length;
        RelayId relayId = 0;
        if (source.Contains(RelayIdSeparator) && !TryParseRelayId(ref source, out relayId))
        {
            return false;
        }

        if (IsIpv4Address(source))
        {// TryParse IPv4
            if (!TryParseIPv4(ref source, ref port, out address4))
            {
                return false;
            }

            if (!source.IsEmpty && source[0] == '[')
            {
                var ipv4Port = port;
                if (!TryParseIPv6(ref source, ref port, out address6a, out address6b) || port != ipv4Port)
                {
                    return false;
                }
            }
        }
        else
        {
            // TryParse IPv6
            if (!TryParseIPv6(ref source, ref port, out address6a, out address6b))
            {
                return false;
            }
        }

        instance = new(relayId, address4, address6a, address6b, port);
        charsRead = initialLength - source.Length;
        return true;
    }

    /// <summary>
    /// Parses a public address given by a user, and logs an error on failure.
    /// </summary>
    /// <param name="logger">The logger, or <see langword="null"/>.</param>
    /// <param name="source">The text, or <c>alternative</c> for <see cref="Alternative.NetAddress"/>.</param>
    /// <param name="address">The address.</param>
    /// <returns><see langword="true"/> if the text is valid and <see cref="Validate()"/> accepts the address.</returns>
    public static bool TryParse(ILogger? logger, string source, [MaybeNullWhen(false)] out NetAddress address)
    {
        // read = 0;
        if (string.Equals(source, Alternative.Name, StringComparison.OrdinalIgnoreCase))
        {
            address = Alternative.NetAddress;
            // read = Alternative.Name.Length;
            return true;
        }
        else
        {
            if (!NetAddress.TryParse(source, out address, out _))
            {
                logger?.GetWriter(LogLevel.Error)?.Write($"Could not parse: {source.ToString()}");
                return false;
            }

            if (!address.Validate())
            {
                logger?.GetWriter(LogLevel.Error)?.Write($"Invalid node address: {source.ToString()}");
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Gets a value indicating whether an IPv4 address and a port are set.
    /// </summary>
    public bool IsValidIpv4 => this.Port != 0 && this.Address4 != 0;

    /// <summary>
    /// Gets a value indicating whether an IPv6 address and a port are set.
    /// </summary>
    public bool IsValidIpv6 => this.Port != 0 && (this.Address6A != 0 || this.Address6B != 0);

    /// <summary>
    /// Gets a value indicating whether both addresses and a port are set.
    /// </summary>
    public bool IsValidIpv4AndIpv6 => this.Port != 0 && this.Address4 != 0 && (this.Address6A != 0 || this.Address6B != 0);

    /// <summary>
    /// Gets a value indicating whether an address and a port are set. It does not tell whether the address is public; see <see cref="Validate()"/>.
    /// </summary>
    public bool IsValid => this.Port != 0 && (this.Address4 != 0 || this.Address6A != 0 || this.Address6B != 0);

    /// <summary>
    /// Gets the exact length of the text form.
    /// </summary>
    /// <returns>The number of characters.</returns>
    public int GetStringLength()
    {
        if (!this.IsValid)
        {
            return 0;
        }

        var length = 0;
        if (this.RelayId != 0)
        {// 12345&
            length += BaseHelper.CountDecimalChars(this.RelayId) + 1;
        }

        if (this.IsValidIpv4)
        {// 1.2.3.4:12345
            Span<byte> ipv4byte = stackalloc byte[4];
            BitConverter.TryWriteBytes(ipv4byte, this.Address4);

            length += 4;
            length += BaseHelper.CountDecimalChars(ipv4byte[0]);
            length += BaseHelper.CountDecimalChars(ipv4byte[1]);
            length += BaseHelper.CountDecimalChars(ipv4byte[2]);
            length += BaseHelper.CountDecimalChars(ipv4byte[3]);
            length += BaseHelper.CountDecimalChars(this.Port);
        }

        if (this.IsValidIpv6)
        {// [1:2:3:4]:12345
            // Measure with the same formatter as TryFormat: IPAddress writes IPv4-mapped, IPv4-compatible, and ISATAP addresses
            // with a dotted IPv4 suffix, which counting hex groups undercounts.
            Span<byte> ipv6byte = stackalloc byte[16];
            BitConverter.TryWriteBytes(ipv6byte, this.Address6A);
            BitConverter.TryWriteBytes(ipv6byte.Slice(sizeof(ulong)), this.Address6B);
            Span<char> ipv6chars = stackalloc char[45]; // Maximum IPv6 text length without a scope ID.
            new IPAddress(ipv6byte).TryFormat(ipv6chars, out var ipv6length);
            length += ipv6length + 3 + BaseHelper.CountDecimalChars(this.Port);
        }

        return length;
    }

    /// <summary>
    /// Writes the text form of the address.
    /// </summary>
    /// <param name="destination">The destination.</param>
    /// <param name="charsWritten">The number of characters written.</param>
    /// <param name="conversionOptions">Not used.</param>
    /// <returns><see langword="false"/> if the destination is too short. An address that is not valid is written as an empty text.</returns>
    public bool TryFormat(Span<char> destination, out int charsWritten, IConversionOptions? conversionOptions = default)
    {// 15 + 1 + 5, 45 + 1 + 5 + 2
        charsWritten = 0;
        if (!this.IsValid)
        {
            return true;
        }

        var span = destination;
        if (this.RelayId != 0)
        {
            if (!this.RelayId.TryFormat(span, out charsWritten))
            {
                return false;
            }

            span = span.Slice(charsWritten);

            if (span.Length == 0)
            {
                charsWritten = 0;
                return false;
            }

            span[0] = RelayIdSeparator;
            span = span.Slice(1);
        }

        if (this.IsValidIpv4)
        {
            Span<byte> ipv4byte = stackalloc byte[4];
            BitConverter.TryWriteBytes(ipv4byte, this.Address4);
            for (var i = 0; i < ipv4byte.Length; i++)
            {
                if (i > 0)
                {
                    if (span.IsEmpty)
                    {
                        charsWritten = 0;
                        return false;
                    }

                    span[0] = '.';
                    span = span.Slice(1);
                }

                if (!ipv4byte[i].TryFormat(span, out charsWritten))
                {
                    return false;
                }

                span = span.Slice(charsWritten);
            }

            if (span.Length == 0)
            {
                charsWritten = 0;
                return false;
            }

            span[0] = ':';
            span = span.Slice(1);

            if (!this.Port.TryFormat(span, out charsWritten))
            {
                return false;
            }

            span = span.Slice(charsWritten);
        }

        if (this.IsValidIpv6)
        {
            if (span.Length == 0)
            {
                charsWritten = 0;
                return false;
            }

            span[0] = '[';
            span = span.Slice(1);

            Span<byte> ipv6byte = stackalloc byte[16];
            BitConverter.TryWriteBytes(ipv6byte, this.Address6A);
            BitConverter.TryWriteBytes(ipv6byte.Slice(sizeof(ulong)), this.Address6B);
            var ipv6 = new IPAddress(ipv6byte);
            if (!ipv6.TryFormat(span, out charsWritten))
            {
                return false;
            }

            span = span.Slice(charsWritten);

            if (span.Length < 2)
            {
                charsWritten = 0;
                return false;
            }

            span[0] = ']';
            span[1] = ':';
            span = span.Slice(2);

            if (!this.Port.TryFormat(span, out charsWritten))
            {
                return false;
            }

            span = span.Slice(charsWritten);
        }

        charsWritten = destination.Length - span.Length;
        return true;
    }

    /// <summary>
    /// Determines whether the ports and at least one of the IP addresses are equal. The relay ids are ignored.
    /// </summary>
    /// <param name="other">The address to compare.</param>
    /// <returns><see langword="true"/> if both addresses can refer to the same node.</returns>
    public bool EqualsIpv4OrIpv6(NetAddress other)
    {
        if (this.Port != other.Port)
        {
            return false;
        }

        if (this.Address4 != 0 &&
            this.Address4 == other.Address4)
        {
            return true;
        }
        else if ((this.Address6A != 0 || this.Address6B != 0) &&
            this.Address6A == other.Address6A && this.Address6B == other.Address6B)
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Determines whether an endpoint has the same port and the address of its family. The relay id is ignored.
    /// </summary>
    /// <param name="endpoint">The endpoint to compare.</param>
    /// <returns><see langword="true"/> if the endpoint matches.</returns>
    public bool Equals(IPEndPoint? endpoint)
    {
        if (endpoint is null)
        {
            return false;
        }

        Span<byte> span = stackalloc byte[16];
        if (endpoint.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            if (this.IsValidIpv4)
            {
                endpoint.Address.TryWriteBytes(span, out _);
                return this.Port == endpoint.Port && this.Address4 == BitConverter.ToUInt32(span);
            }
        }
        else if (endpoint.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            if (this.IsValidIpv6)
            {
                endpoint.Address.TryWriteBytes(span, out _);
                return this.Port == endpoint.Port && this.Address6A == BitConverter.ToUInt64(span) && this.Address6B == BitConverter.ToUInt64(span.Slice(sizeof(ulong)));
            }
        }

        return false;
    }

    /// <summary>
    /// Determines whether one of the IP addresses is a loopback, private, shared, or link-local address.
    /// </summary>
    /// <returns><see langword="true"/> if the node is on this computer or in a local network.</returns>
    public bool IsPrivateOrLocalLoopbackAddress()
    {
        return (this.IsValidIpv4 && IsPrivateOrLocalLoopbackAddressIPv4(this.Address4)) ||
            (this.IsValidIpv6 && this.IsPrivateOrLocalLoopbackAddressIPv6());
    }

    /*[MethodImpl(MethodImplOptions.AggressiveInlining)]
    public IPEndPoint? TryCreateIpv4()
    {
        if (this.IsValidIpv4)
        {
            return new(this.Address4, this.Port);
        }
        else
        {
            return default;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public IPEndPoint? TryCreateIpv6()
    {
        if (this.IsValidIpv6)
        {
            Span<byte> ipv6byte = stackalloc byte[16];
            BitConverter.TryWriteBytes(ipv6byte, this.Address6A);
            BitConverter.TryWriteBytes(ipv6byte.Slice(sizeof(ulong)), this.Address6B);
            var ipv6 = new IPAddress(ipv6byte);
            return new(ipv6, this.Port);
        }
        else
        {
            return default;
        }
    }*/

    /// <summary>
    /// Creates the IPv4 endpoint.
    /// </summary>
    /// <param name="endPoint">The endpoint. Its <see cref="IPEndPoint"/> can be shared with other callers and with the connections of the library, and must not be modified.</param>
    /// <returns><see langword="false"/> if there is no IPv4 address.</returns>
    /// <remarks>The <see cref="IPEndPoint"/> of a recently converted address is reused, so that repeated calls for an address do not allocate memory.</remarks>
    public bool TryCreateIpv4(ref NetEndpoint endPoint)
    {
        if (!this.IsValidIpv4)
        {
            return false;
        }

        // Every connection attempt and every request without a connection converts its address, mostly one that was converted before.
        ref var slot = ref Ipv4EndPointCache[(int)(unchecked((this.Address4 ^ this.Port) * 2654435761u) >> (32 - EndPointCacheBits))];
        var ipEndPoint = Volatile.Read(ref slot);
        if (ipEndPoint is null ||
            ipEndPoint.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork ||
            !this.Equals(ipEndPoint))
        {// Not cached, another address in this slot, or an instance that a caller modified.
            ipEndPoint = new(this.Address4, this.Port);
            Volatile.Write(ref slot, ipEndPoint); // A concurrent call can store another instance. Each call still returns an endpoint of its own address.
        }

        endPoint = new(this.RelayId, ipEndPoint);
        return true;
    }

    /// <summary>
    /// Creates the IPv6 endpoint.
    /// </summary>
    /// <param name="endPoint">The endpoint. Its <see cref="IPEndPoint"/> can be shared with other callers and with the connections of the library, and must not be modified.</param>
    /// <returns><see langword="false"/> if there is no IPv6 address.</returns>
    /// <remarks>The <see cref="IPEndPoint"/> of a recently converted address is reused, so that repeated calls for an address do not allocate memory.</remarks>
    public bool TryCreateIpv6(ref NetEndpoint endPoint)
    {
        if (!this.IsValidIpv6)
        {
            return false;
        }

        ref var slot = ref Ipv6EndPointCache[(int)(unchecked((this.Address6A ^ (this.Address6B * 0x9E3779B97F4A7C15ul) ^ this.Port) * 0x9E3779B97F4A7C15ul) >> (64 - EndPointCacheBits))];
        var ipEndPoint = Volatile.Read(ref slot);
        if (ipEndPoint is null ||
            ipEndPoint.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6 ||
            !this.Equals(ipEndPoint) ||
            HasScopeId(ipEndPoint.Address))
        {// Not cached, another address in this slot, or an instance that a caller modified.
            Span<byte> ipv6byte = stackalloc byte[16];
            BitConverter.TryWriteBytes(ipv6byte, this.Address6A);
            BitConverter.TryWriteBytes(ipv6byte.Slice(sizeof(ulong)), this.Address6B);
            var ipv6 = new IPAddress(ipv6byte);
            ipEndPoint = new(ipv6, this.Port);
            Volatile.Write(ref slot, ipEndPoint); // A concurrent call can store another instance. Each call still returns an endpoint of its own address.
        }

        endPoint = new(this.RelayId, ipEndPoint);
        return true;
    }

    /*[MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void CreateIPEndPoint(out IPEndPoint endPoint)
    {
        if (this.IsValidIpv4)
        {
            endPoint = new(this.Address4, this.Port);
        }
        else if (this.IsValidIpv6)
        {
            Span<byte> ipv6byte = stackalloc byte[16];
            BitConverter.TryWriteBytes(ipv6byte, this.Address6A);
            BitConverter.TryWriteBytes(ipv6byte.Slice(sizeof(ulong)), this.Address6B);
            var ipv6 = new IPAddress(ipv6byte);
            endPoint = new(this.Address4, this.Port);
        }
        else
        {
            endPoint = new(0, 0);
        }
    }*/

    /// <summary>
    /// Determines whether all IP addresses are public unicast addresses. Loopback and private addresses are usable for connections but are not accepted here.
    /// </summary>
    /// <returns><see langword="true"/> if the address can be shared with other nodes on the internet.</returns>
    public bool Validate()
    {
        var ipv4 = this.IsValidIpv4;
        var ipv6 = this.IsValidIpv6;
        if (!ipv4 && !ipv6)
        {
            return false;
        }

        if (SkipValidation)
        {
            return true;
        }

        /* Port number is not checked because it may be changed by NAT
        if (this.Port < NetConstants.MinPort || this.Port > NetConstants.MaxPort)
        {
            return false;
        }*/

        if (ipv4)
        {
            if (!Validate4(this.Address4))
            {
                return false;
            }
        }

        if (ipv6)
        {
            if (!Validate6(this.Address6A, this.Address6B))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Gets the text form, which <see cref="TryParse(ReadOnlySpan{char}, out NetAddress)"/> can read.
    /// </summary>
    /// <returns>The text form, or an empty text if the address is not valid.</returns>
    public override string ToString()
    {
        Span<char> span = stackalloc char[MaxStringLength];
        return this.TryFormat(span, out var written) ? span.Slice(0, written).ToString() : string.Empty;
    }

    /*public bool Equals(NetAddress other)
        => this.RelayId == other.RelayId &&
        this.Port == other.Port &&
        this.Address4 == other.Address4 &&
        this.Address6A == other.Address6A &&
        this.Address6B == other.Address6B;

    public override int GetHashCode()
        => HashCode.Combine(this.RelayId, this.Port, this.Address4, this.Address6A, this.Address6B);*/

    private static bool TryParseRelayId(ref ReadOnlySpan<char> source, out RelayId relayId)
    {// 123:1.2.3.4:456, 1.2.3.4:456, []
        relayId = 0;
        var i = 0;
        for (; i < source.Length; i++)
        {
            var c = source[i];
            if (c >= '0' && c <= '9')
            {
                continue;
            }
            else if (c == '.' || c == ':')
            {// IPv4 or IPv6
                return false;
            }
            else
            {
                break;
            }
        }

        if (i == 0 || i >= source.Length || source[i] != RelayIdSeparator)
        {
            return false;
        }

        var result = RelayId.TryParse(source.Slice(0, i), out relayId);
        if (result)
        {
            source = source.Slice(i + 1);
        }

        return result;
    }

    private static bool TryParseIPv4(ref ReadOnlySpan<char> source, ref ushort port, out uint address4)
    {
        address4 = 0;

        var index = source.IndexOf(':');
        if (index < 0)
        {
            return false;
        }

        var sourceAddress = source.Slice(0, index); // "1.2.3.4"
        source = source.Slice(index + 1); // :"xxxx"
        var sourcePort = source;

        if (!IPAddress.TryParse(sourceAddress, out var ipAddress) ||
            ipAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return false;
        }

        Span<byte> span = stackalloc byte[4];
        ipAddress.TryWriteBytes(span, out _);
        address4 = BitConverter.ToUInt32(span);

        int digitCount;
        for (digitCount = 0; digitCount < sourcePort.Length; digitCount++)
        {
            if (sourcePort[digitCount] >= '0' && sourcePort[digitCount] <= '9')
            {
                continue;
            }
            else
            {
                break;
            }
        }

        if (digitCount == 0)
        {
            return false;
        }
        else
        {
            sourcePort = sourcePort.Slice(0, digitCount);
        }

        if (!ushort.TryParse(sourcePort, out var p))
        {
            return false;
        }

        port = p;
        source = source.Slice(digitCount);
        return true;
    }

    private static bool TryParseIPv6(ref ReadOnlySpan<char> source, ref ushort port, out ulong address6a, out ulong address6b)
    {// [ipv6 address]:port
        address6a = 0;
        address6b = 0;

        if (source.Length == 0)
        {
            return false;
        }

        ReadOnlySpan<char> sourceAddress;
        ReadOnlySpan<char> sourcePort;
        int index;
        if (source[0] == '[')
        {// [123::1]:Port
            index = source.IndexOf(']');
            if (index < 0)
            {
                return false;
            }

            sourceAddress = source.Slice(1, index - 1); // "123::1"
            source = source.Slice(index + 1);
            if (source.IsEmpty || source[0] != ':')
            {
                return false;
            }

            sourcePort = source.Slice(1); // :"xxxx"
        }
        else
        {// 123::1:Port
            index = source.LastIndexOf(':');
            if (index < 0)
            {
                return false;
            }

            sourceAddress = source.Slice(0, index);
            sourcePort = source.Slice(index + 1);
        }

        source = sourcePort;

        if (!IPAddress.TryParse(sourceAddress, out var ipAddress) ||
            ipAddress.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            return false;
        }

        Span<byte> span = stackalloc byte[16];
        ipAddress.TryWriteBytes(span, out _);
        address6a = BitConverter.ToUInt64(span);
        span = span.Slice(sizeof(ulong));
        address6b = BitConverter.ToUInt64(span);

        int digitCount;
        for (digitCount = 0; digitCount < sourcePort.Length;)
        {
            if (sourcePort[digitCount] >= '0' && sourcePort[digitCount] <= '9')
            {
                digitCount++;
            }
            else
            {
                break;
            }
        }

        if (digitCount == 0)
        {
            return false;
        }
        else
        {
            sourcePort = sourcePort.Slice(0, digitCount);
        }

        if (!ushort.TryParse(sourcePort, out var p))
        {
            return false;
        }

        port = p;
        source = source.Slice(digitCount);
        return true;
    }

    private static bool IsIpv4Address(ReadOnlySpan<char> source)
    {
        if (source.Length == 0)
        {
            return false;
        }
        else if (source[0] == '[')
        {// IPv6
            return false;
        }

        foreach (var x in source)
        {
            if (x == '.')
            {// IPv4
                return true;
            }
            else if (x == ':')
            {// IPv6
                return false;
            }
        }

        return false; // Unknown
    }

    private static bool Validate4(uint address4)
    {
        Span<byte> address = stackalloc byte[4];
        BitConverter.TryWriteBytes(address, address4);

        if (address[0] == 0 || address[0] == 10 || address[0] == 127 || address[0] >= 224)
        {// Current network, Private network, loopback, multicast, reserved, and broadcast addresses.
            return false;
        }
        else if (address[0] == 100)
        {
            if (address[1] >= 64 && address[1] <= 127)
            {// Private network
                return false;
            }
        }
        else if (address[0] == 169 && address[1] == 254)
        {// Link-local addresses.
            return false;
        }
        else if (address[0] == 172)
        {// Private network
            if (address[1] >= 16 && address[1] <= 31)
            {
                return false;
            }
        }
        else if (address[0] == 192)
        {
            if (address[1] == 0)
            {
                if (address[2] == 0 || address[2] == 2)
                {
                    return false;
                }
            }
            else if (address[1] == 88 && address[2] == 99)
            {
                return false;
            }
            else if (address[1] == 168)
            {// Private network
                return false;
            }
        }
        else if (address[0] == 198)
        {
            if (address[1] == 18 || address[1] == 19 ||
                (address[1] == 51 && address[2] == 100))
            {// Benchmarking, documentation
                return false;
            }
        }
        else if (address[0] == 203 && address[1] == 0 && address[2] == 113)
        {// Documentation
            return false;
        }

        return true;
    }

    private static bool Validate6(ulong address6A, ulong address6B)
    {
        if (TryGetMappedIpv4(address6A, address6B, out var address4))
        {
            return Validate4(address4);
        }

        if (address6A == 0 && (address6B == 0 || address6B == 0x0100000000000000))
        {// Unspecified address, Loopback address
            return false;
        }

        var b0 = (byte)address6A;
        var b1 = (byte)(address6A >> 8);
        if (b0 == 0xFC || b0 == 0xFD || b0 == 0xFF)
        {// Unique local address, multicast address
            return false;
        }
        else if (b0 == 0xFE)
        {
            if (b1 >= 0x80 && b1 <= 0xBF)
            {// Link-local address
                return false;
            }
        }
        else if (b0 == 0x20 && b1 == 0x01)
        {// 2001
            var b2 = (byte)(address6A >> 16);
            var b3 = (byte)(address6A >> 24);
            if (b2 == 0x0D && b3 == 0xB8)
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryGetMappedIpv4(ulong address6A, ulong address6B, out uint address4)
    {
        Span<byte> suffix = stackalloc byte[8];
        BitConverter.TryWriteBytes(suffix, address6B);
        if (address6A == 0 && suffix[0] == 0 && suffix[1] == 0 && suffix[2] == 0xff && suffix[3] == 0xff)
        {
            address4 = BitConverter.ToUInt32(suffix.Slice(4));
            return true;
        }

        address4 = 0;
        return false;
    }

    private static bool IsPrivateOrLocalLoopbackAddressIPv4(uint address4)
    {
        Span<byte> address = stackalloc byte[4];
        BitConverter.TryWriteBytes(address, address4);
        if (address[0] == 10 || address[0] == 127)
        {// Private network, loopback addresses.
            return true;
        }
        else if (address[0] == 100)
        {
            if (address[1] >= 64 && address[1] <= 127)
            {// Private network
                return true;
            }
        }
        else if (address[0] == 172)
        {// Private network
            if (address[1] >= 16 && address[1] <= 31)
            {
                return true;
            }
        }
        else if (address[0] == 192)
        {
            if (address[1] == 168)
            {// Private network
                return true;
            }
        }

        return false;
    }

    private static bool HasScopeId(IPAddress ipAddress)
    {// The endpoints of this struct have no scope id. The scope id of an IPv4 address cannot be read: the property throws an exception.
        return ipAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && ipAddress.ScopeId != 0;
    }

    private bool IsPrivateOrLocalLoopbackAddressIPv6()
    {
        if (TryGetMappedIpv4(this.Address6A, this.Address6B, out var address4))
        {
            return IsPrivateOrLocalLoopbackAddressIPv4(address4);
        }

        if (this.Address6A == 0 && this.Address6B == 0x0100000000000000)
        {// Loopback address
            return true;
        }

        Span<byte> b = stackalloc byte[8];
        BitConverter.TryWriteBytes(b, this.Address6A);
        if (b[0] == 0xFC || b[0] == 0xFD)
        {// Unique local address
            return true;
        }
        else if (b[0] == 0xFE)
        {
            if (b[1] >= 0x80 && b[1] <= 0xBF)
            {// Link-local address
                return true;
            }
        }

        return false;
    }
}
