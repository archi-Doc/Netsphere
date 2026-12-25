// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Net;
using Arc.Collections;
using Arc.Crypto;
using Netsphere;
using Netsphere.Crypto;
using Netsphere.Packet;
using Netsphere.Relay;
using Netsphere.Stats;
using Tinyhand;
using Xunit;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// Small values without a network: what packets and relay data keep when they are serialized, their text forms, and the rejection of data that has the wrong size.
/// </summary>
[Collection(NetFixtureCollection.Name)] // RelayTest switches the validation of addresses off for a moment, which affects the whole process.
public class PacketValueTest
{
    [Fact]
    public void PacketsKeepTheirContent()
    {
        Assert.True(NetAddress.TryParse("1.2.3.4:49152", out var address, out _));
        var sesami = Copy(new OpenSesamiResponse(address));
        Assert.Equal(address, sesami.SecretAddress);
        Assert.Equal(address.ToString(), sesami.ToString());
        Assert.NotNull(Copy(new OpenSesamiPacket()));
        Assert.Equal(PacketType.OpenSesami, OpenSesamiPacket.PacketType);
        Assert.Equal(PacketType.OpenSesamiResponse, OpenSesamiResponse.PacketType);

        Assert.Equal("text", Copy(new PingPacket("text")).ToString());
        var endpoint = new NetEndpoint(0, new IPEndPoint(IPAddress.Parse("1.2.3.4"), 49152));
        var named = Copy(new PingPacketResponse(endpoint, "text", 5));
        Assert.Equal(endpoint, named.SourceEndpoint);
        Assert.Equal($"text {endpoint} 5", named.ToString());
        Assert.Equal($"{endpoint} 5", new PingPacketResponse(endpoint, string.Empty, 5).ToString());
    }

    [Fact]
    public void RelayDataKeepsItsContent()
    {
        var agreement = new RelayAgreement();
        Assert.Equal(Mics.FromSeconds(5), agreement.KnownMinimumRetentionMics);
        agreement.OuterRelayId = 7;
        agreement.OuterNode = Alternative.NetNode;
        agreement.UnknownPacketsPerSecond = 9;
        Assert.Equal(agreement, Copy(agreement));

        var response = new AssignRelayResponse(RelayResult.Success, 2, 3, 4, 5, Alternative.NetNode);
        var copy = Copy(response);
        Assert.Equal(response.Result, copy.Result);
        Assert.Equal(response.InnerRelayId, copy.InnerRelayId);
        Assert.Equal(response.OuterRelayId, copy.OuterRelayId);
        Assert.Equal(response.RelayPoint, copy.RelayPoint);
        Assert.Equal(response.RetensionMics, copy.RetensionMics);
        Assert.Equal(Alternative.NetNode.Address, copy.RelayNetAddress);
    }

    [Fact]
    public void ARelayPacketWithoutTheRequiredSizeIsNotChanged()
    {
        var memory = BytePool.Default.Rent(200).AsMemory(0, 100);
        try
        {
            memory.Owner!.Array.AsSpan().Clear();
            var key = new byte[Aegis128L.KeySize + Aegis128L.NonceSize];
            RelayHelper.Encrypt(key[1..], ref memory); // The key is too short.
            Assert.Equal(100, memory.Length);

            var small = memory.Slice(0, RelayHeader.RelayIdLength + sizeof(uint) - 1); // No room for the salt.
            RelayHelper.Encrypt(key, ref small);
            Assert.Equal(RelayHeader.RelayIdLength + sizeof(uint) - 1, small.Length);

            var unpooled = BytePool.RentedMemory.CreateFrom(new byte[100]); // There may be no room for the tag behind it.
            RelayHelper.Encrypt(key, ref unpooled);
            Assert.Equal(100, unpooled.Length);
            Assert.Equal(-1, unpooled.Span.IndexOfAnyExcept((byte)0));
            Assert.Equal(-1, memory.Span.IndexOfAnyExcept((byte)0));

            RelayHelper.Encrypt(key, ref memory);
            Assert.True(memory.Length > 100); // The tag was added.
        }
        finally
        {
            memory.Return();
        }
    }

    [Fact]
    public void KeysRejectBuffersOfAnotherSize()
    {
        var seedKey = SeedKey.NewSignature();
        Assert.ThrowsAny<ArgumentException>(() => SeedKey.New(new byte[SeedKeyHelper.SeedSize - 1], KeyOrientation.Signature));
        Assert.ThrowsAny<ArgumentException>(() => seedKey.Sign([1, 2, 3], new byte[SeedKeyHelper.SignatureSize - 1]));
        Assert.ThrowsAny<ArgumentException>(() => seedKey.DeriveKeyMaterial(Alternative.PublicKey, new byte[1]));
        Assert.ThrowsAny<ArgumentException>(() => SeedKeyHelper.TryParsePublicKey(KeyOrientation.Signature, "text", new byte[1], out _));
        Assert.ThrowsAny<ArgumentException>(() => SeedKeyHelper.SetChecksum(new byte[1]));
        Assert.ThrowsAny<ArgumentException>(() => SeedKeyHelper.ValidateChecksum(new byte[1]));
    }

    [Fact]
    public void PublicKeysAreComparedAndWritten()
    {
        var publicKey = SeedKey.NewSignature().GetSignaturePublicKey();
        var other = SeedKey.NewSignature().GetSignaturePublicKey();
        var copy = publicKey;
        Assert.True(publicKey.Equals(ref copy));
        Assert.False(publicKey.Equals(ref other));
        Assert.True(publicKey.Validate());
        Assert.False(default(SignaturePublicKey).Validate());

        // The announced lengths are enough for the text.
        var text = new char[SignaturePublicKey.MaxStringLength];
        Assert.True(publicKey.TryFormat(text, out var written));
        Assert.Equal(publicKey.GetStringLength(), written);
        Assert.True(SignaturePublicKey.TryParse(text.AsSpan(0, written), out var parsed, out _));
        Assert.Equal(publicKey, parsed);
        Assert.True(publicKey.TryFormatWithoutBracket(text, out written));
        Assert.True(SignaturePublicKey.TryParse(text.AsSpan(0, written), out parsed, out _));
        Assert.Equal(publicKey, parsed);
    }

    [Theory]
    [InlineData("1.2.3.4")] // Without a port.
    [InlineData("[2606:4700:4700::1111")] // The bracket is not closed.
    [InlineData("12:1.2.3.4:49152")] // A relay id is followed by another character.
    [InlineData("&1.2.3.4:49152")] // The relay id is missing.
    [InlineData("12&")] // The address is missing.
    [InlineData("1.2.3.4:x")] // The port is missing.
    public void AddressesInAnotherNotationAreRejected(string text)
    {
        Assert.False(NetAddress.TryParse(text, out var address, out _));
        Assert.False(address.IsValid);
    }

    [Theory]
    [InlineData("100.128.0.1", true)] // Behind the range of carrier-grade NAT.
    [InlineData("100.64.0.1", false)]
    [InlineData("192.88.99.1", false)] // 6to4 relay anycast.
    [InlineData("192.88.98.1", true)]
    [InlineData("8.8.8.8", true)]
    [InlineData("2001:db8::1", false)] // Documentation.
    [InlineData("2001:4860:4860::8844", true)]
    public void OnlyPublicAddressesAreValid(string text, bool valid)
    {
        Assert.Equal(valid, NetAddress.Validate(IPAddress.Parse(text)));
        Assert.Equal(valid, new NetAddress(IPAddress.Parse(text), 49152).Validate());
    }

    [Theory]
    [InlineData("100.127.0.1", true)]
    [InlineData("100.128.0.1", false)]
    [InlineData("fe80::1", true)]
    [InlineData("fec0::1", false)]
    public void PrivateAddressesAreRecognized(string text, bool isPrivate)
        => Assert.Equal(isPrivate, new NetAddress(IPAddress.Parse(text), 49152).IsPrivateOrLocalLoopbackAddress());

    [Fact]
    public void AgreementsAreComparedByTheirLimits()
    {
        var limited = new ConnectionAgreement { MaxStreamLength = 1_000, };
        var unlimited = new ConnectionAgreement { MaxStreamLength = -1, };
        Assert.False(unlimited.IsInclusive(limited));
        Assert.True(limited.IsInclusive(unlimited));

        var before = limited with { };
        limited.AcceptAll(null); // Nothing is requested.
        Assert.Equal(before, limited);
        limited.AcceptAll(unlimited);
        Assert.Equal(-1, limited.MaxStreamLength);
    }

    [Fact]
    public void ResultsDescribeThemselves()
    {
        Assert.True(new NetResponse(NetResult.Success).IsSuccess);
        Assert.False(new NetResponse(NetResult.Timeout).IsSuccess);
        Assert.Equal("{ Result = Timeout, Value = }", new NetResultAndValue<string>(NetResult.Timeout).ToString());
        Assert.Equal("{ Result = Success, Value = 5}", new NetResultAndValue<int>(5).ToString());

        Assert.True(new AddressQueryResult("uri", IPAddress.Loopback) is { IsValidIpv4: true, IsValidIpv6: false, });
        Assert.True(new AddressQueryResult("uri", IPAddress.IPv6Loopback) is { IsValidIpv4: false, IsValidIpv6: true, });
        Assert.True(new AddressQueryResult("uri", null) is { IsValidIpv4: false, IsValidIpv6: false, });
        Assert.False(new CertificateToken<ConnectionAgreement>(new()).Equals(null));
    }

    [Fact]
    public void AnInterfaceWithoutGeneratedCodeIsNotAService()
    {
        Assert.Throws<InvalidOperationException>(() => StaticNetService.CreateFrontend<IUnknownService>(null!));
        Assert.False(StaticNetService.AddNetService<IUnknownService, UnknownService>());
    }

    private static T Copy<T>(T value)
        => TinyhandSerializer.Deserialize<T>(TinyhandSerializer.Serialize(value))!;

    private interface IUnknownService : INetService
    {
    }

    private sealed class UnknownService : IUnknownService
    {
    }
}
