// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Arc.Collections;
using Arc.Crypto;
using Arc.Unit;
using Microsoft.Extensions.DependencyInjection;
using Netsphere;
using Netsphere.Crypto;
using Netsphere.Packet;
using Netsphere.Relay;
using Netsphere.Stats;
using Netsphere.Version;
using Tinyhand;
using Xunit;

namespace xUnitTest.NetsphereTest;

[Collection(NetFixtureCollection.Name)]
public class PacketReviewTest
{
    private const int HashOffset = 4; // Source and destination relay ids.
    private const int TypeOffset = HashOffset + sizeof(uint);
    private const int IdOffset = TypeOffset + sizeof(ushort);
    private const int ContentOffset = IdOffset + sizeof(ulong);

    private readonly NetFixture fixture;

    public PacketReviewTest(NetFixture fixture) => this.fixture = fixture;

    private NetTerminal Terminal => this.fixture.NetUnit.NetTerminal;

    private NetBase NetBase => this.fixture.NetUnit.NetBase;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PunchIsAnsweredAtTheDestination(bool relayed)
    {
        var destination = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, this.Terminal.Port));
        var relay = relayed ? new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, Alternative.Port)) : default;
        var packet = new PunchPacket(relay, destination);
        Assert.Equal(relayed ? $"{relay}->{destination}" : $"->{destination}", packet.ToString());

        var response = await this.Terminal.PacketTerminal.SendAndReceive<PunchPacket, PunchPacketResponse>(Alternative.NetAddress, packet, 0, TestContext.Current.CancellationToken);
        Assert.Equal(NetResult.Success, response.Result);
        Assert.NotNull(response.Value);
    }

    [Fact]
    public async Task UnansweredRequestsTimeOut()
    {
        using var settings = new RetrySettings(this.Terminal.PacketTerminal);
        var destination = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, this.Terminal.Port));

        // A punch without a destination, and a version request without a handler.
        Assert.Equal(NetResult.Timeout, (await this.Send<PunchPacket, PunchPacketResponse>(new())).Result);
        Assert.Equal(NetResult.Timeout, (await this.Send<GetVersionPacket, GetVersionResponse>(new())).Result);
        Assert.Equal(NetResult.Timeout, (await this.Send<UpdateVersionPacket, UpdateVersionResponse>(new())).Result);

        // Ping and punch are disabled, but a ping from a local address is still answered.
        this.NetBase.NetOptions.EnablePing = false;
        try
        {
            Assert.Equal(NetResult.Timeout, (await this.Send<PunchPacket, PunchPacketResponse>(new(default, destination))).Result);
            this.Terminal.PacketTerminal.RetransmissionTimeoutMics = 1_000_000; // This request is answered, so it may take longer.
            Assert.Equal(NetResult.Success, (await this.Send<PingPacket, PingPacketResponse>(new("local"))).Result);
        }
        finally
        {
            this.NetBase.NetOptions.EnablePing = true;
        }
    }

    [Fact]
    public async Task CustomPacketHandlerAnswersVersionRequests()
    {
        var seedKey = SeedKey.NewSignature();
        var version = new VersionInfo(3, VersionInfo.Kind.Release, Mics.GetCorrected(), 7);
        var token = new CertificateToken<VersionInfo>(version);
        seedKey.Sign(token);
        VersionInfo? updated = default;
        this.NetBase.SetRespondPacketFunc((packetId, packetType, content) =>
        {
            if (packetType == PacketType.GetVersion)
            {
                var request = TinyhandSerializer.Deserialize<GetVersionPacket>(content.Span)!;
                PacketTerminal.CreatePacket(packetId, request.VersionKind == VersionInfo.Kind.Release ? new GetVersionResponse(token) : new GetVersionResponse(), out var response);
                return response;
            }
            else if (packetType == PacketType.UpdateVersion)
            {
                var request = TinyhandSerializer.Deserialize<UpdateVersionPacket>(content.Span)!;
                var valid = request.Token?.ValidateAndVerify(0) == true;
                updated = valid ? request.Token!.Target : default;
                PacketTerminal.CreatePacket(packetId, new UpdateVersionResponse(valid ? UpdateVersionResult.Success : UpdateVersionResult.WrongSignature), out var response);
                return response;
            }

            return default;
        });

        try
        {
            var release = await this.Send<GetVersionPacket, GetVersionResponse>(new(VersionInfo.Kind.Release));
            Assert.Equal(NetResult.Success, release.Result);
            Assert.True(release.Value!.Token!.ValidateAndVerify(0));
            Assert.True(token.Equals(release.Value.Token));
            Assert.Equal(version, release.Value.Token.Target);

            var development = await this.Send<GetVersionPacket, GetVersionResponse>(new());
            Assert.Equal(NetResult.Success, development.Result);
            Assert.Null(development.Value!.Token);

            var update = await this.Send<UpdateVersionPacket, UpdateVersionResponse>(new(token));
            Assert.Equal(UpdateVersionResult.Success, update.Value!.Result);
            Assert.Equal(version, updated);
            update = await this.Send<UpdateVersionPacket, UpdateVersionResponse>(new(new CertificateToken<VersionInfo>(version)));
            Assert.Equal(UpdateVersionResult.WrongSignature, update.Value!.Result);
            Assert.Null(updated);
        }
        finally
        {
            this.NetBase.RespondPacketFunc = default;
        }
    }

    [Fact]
    public async Task UndecodableResponseReportsDeserializationFailure()
    {
        this.NetBase.SetRespondPacketFunc((packetId, packetType, content) =>
        {
            PacketTerminal.CreatePacket(packetId, new GetVersionResponse(new CertificateToken<VersionInfo>(new(1, VersionInfo.Kind.Release, 1, 1))), out var response);
            response.Span.Slice(ContentOffset).Fill(0xc1); // Never used in MessagePack.
            WriteHash(response.Span);
            return response;
        });

        try
        {
            var result = await this.Send<GetVersionPacket, GetVersionResponse>(new());
            Assert.Equal(NetResult.DeserializationFailed, result.Result);
            Assert.Null(result.Value);
        }
        finally
        {
            this.NetBase.RespondPacketFunc = default;
        }
    }

    [Fact]
    public async Task InvalidRequestsAreRejectedBeforeSending()
    {
        var packetTerminal = this.Terminal.PacketTerminal;

        // There is no relay circuit.
        foreach (var relayNumber in new[] { 1, -1, int.MaxValue, int.MinValue, })
        {
            Assert.Equal(NetResult.InvalidRelay, (await packetTerminal.SendAndReceive<PingPacket, PingPacketResponse>(Alternative.NetAddress, new(), relayNumber, TestContext.Current.CancellationToken)).Result);
            Assert.Equal(NetResult.InvalidRelay, (await packetTerminal.SendAndReceive<PingPacket, PingPacketResponse>(Alternative.NetAddress, new(), relayNumber, TestContext.Current.CancellationToken, EndpointResolution.PreferIpv6, true)).Result);
            PacketTerminal.CreatePacket(1, new PingPacket(), out var ping);
            Assert.Equal(NetResult.InvalidRelay, packetTerminal.SendPacketWithRelay(new(0, new IPEndPoint(IPAddress.Loopback, Alternative.Port)), ping, false, relayNumber));
        }

        // The address has no endpoint of the requested family.
        Assert.Equal(NetResult.NoNetwork, (await packetTerminal.SendAndReceive<PingPacket, PingPacketResponse>(Alternative.NetAddress, new(), 0, TestContext.Current.CancellationToken, EndpointResolution.Ipv6)).Result);
        PacketTerminal.CreatePacket(1, new PingPacket(), out var packet);
        Assert.Equal(NetResult.InvalidEndpoint, packetTerminal.SendPacketWithoutRelay(default, packet, default));

        // The packet does not fit into a datagram.
        var target = new byte[NetConstants.MaxPacketLength];
        Array.Fill(target, (byte)1);
        PacketTerminal.CreatePacket(1, new GetVersionResponse(new CertificateToken<VersionInfo>(new()) { Signature = target, }), out var large);
        Assert.True(large.Length > NetConstants.MaxPacketLength);
        var endpoint = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, Alternative.Port));
        Assert.Equal(NetResult.InvalidData, packetTerminal.SendPacketWithRelay(endpoint, large.IncrementAndShare(), false, 0));
        Assert.Equal(NetResult.InvalidData, packetTerminal.SendPacketWithoutRelay(endpoint, large.IncrementAndShare(), default));
        Assert.Equal(NetResult.InvalidData, packetTerminal.SendPacket(Alternative.NetAddress, large, default, 0, EndpointResolution.Ipv4, false));

        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();
        Assert.Equal(NetResult.Canceled, (await packetTerminal.SendAndReceive<PingPacket, PingPacketResponse>(Alternative.NetAddress, new(), 0, canceled.Token)).Result);
    }

    [Fact]
    public async Task StoppingCompletesPendingRequests()
    {
        var endpoint = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, Alternative.Port));
        var packetTerminal = this.CreatePacketTerminal(this.Terminal); // Nothing drives this instance, so requests stay pending.
        var pending = packetTerminal.SendAndReceive<PingPacket, PingPacketResponse>(Alternative.NetAddress, new(), 0, TestContext.Current.CancellationToken);
        Assert.False(pending.IsCompleted);

        packetTerminal.Stop();
        Assert.Equal(NetResult.Closed, (await pending.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken)).Result);
        Assert.Equal(NetResult.Closed, (await packetTerminal.SendAndReceive<PingPacket, PingPacketResponse>(Alternative.NetAddress, new(), 0, TestContext.Current.CancellationToken)).Result);
        PacketTerminal.CreatePacket(1, new PingPacket(), out var packet);
        Assert.Equal(NetResult.Closed, packetTerminal.SendPacketWithRelay(endpoint, packet, false, 0));
        PacketTerminal.CreatePacket(1, new PingPacket(), out packet);
        Assert.Equal(NetResult.Closed, packetTerminal.SendPacketWithoutRelay(endpoint, packet, default));
    }

    [Fact]
    public async Task TerminalThatIsNotRunningRefusesRequests()
    {
        var provider = this.fixture.NetUnit.ServiceProvider;
        using var context = new StandaloneTerminal(provider, this.fixture.NetUnit.NetBase, this.fixture.NetUnit.NetStats);
        var terminal = context.Terminal;
        Assert.False(terminal.IsActive);
        Assert.Equal("Main", terminal.NetTerminalString);
        Assert.Equal("Alt", this.fixture.NetUnit.Alternative!.NetTerminalString);

        var ping = await terminal.PacketTerminal.SendAndReceive<PingPacket, PingPacketResponse>(Alternative.NetAddress, new(), 0, TestContext.Current.CancellationToken);
        Assert.Equal(NetResult.Closed, ping.Result);
        Assert.Null(await terminal.Connect(Alternative.NetNode));
        Assert.Null(await terminal.ConnectForRelay(Alternative.NetNode, false, 0));
        Assert.Null(await terminal.UnsafeConnect(Alternative.NetAddress));

        // The terminal stops while a response is awaited.
        var response = await terminal.Wait(new TaskCompletionSource<NetResponse>().Task, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(NetResult.Closed, response.Result);

        var seedKey = SeedKey.NewEncryption();
        terminal.SetNodeSeedKey(seedKey);
        Assert.Equal(seedKey.GetEncryptionPublicKey(), terminal.NodePublicKey);
    }

    [Fact]
    public async Task NodeInformationIsGivenOnlyWhenUnsafeConnectionsAreAllowed()
    {
        var node = await this.Terminal.UnsafeGetNetNode(Alternative.NetAddress);
        Assert.Equal(Alternative.NetNode, node);

        using (var settings = new RetrySettings(this.Terminal.PacketTerminal))
        {
            Assert.Null(await this.Terminal.UnsafeGetNetNode(new(IPAddress.Loopback, 1))); // Nobody listens on this port.
            this.NetBase.AllowUnsafeConnection = false;
            try
            {
                Assert.Null(await this.Terminal.UnsafeGetNetNode(Alternative.NetAddress));
                Assert.Null(await this.Terminal.UnsafeConnect(Alternative.NetAddress));
                Assert.Equal(NetResult.Timeout, (await this.Send<GetInformationPacket, GetInformationPacketResponse>(new())).Result);
            }
            finally
            {
                this.NetBase.AllowUnsafeConnection = true;
            }
        }

        // A node that knows its public address returns it.
        var stats = this.fixture.NetUnit.NetStats;
        var ownNode = typeof(NetStats).GetProperty(nameof(NetStats.OwnNetNode))!;
        var previous = stats.OwnNetNode;
        var address = new NetAddress(IPAddress.Parse("8.8.8.8"), 50000);
        stats.SetOwnNetNodeForTest(address, Alternative.PublicKey);
        try
        {
            Assert.Equal(new NetNode(address, Alternative.PublicKey), await this.Terminal.UnsafeGetNetNode(Alternative.NetAddress));
        }
        finally
        {
            ownNode.SetValue(stats, previous);
        }
    }

    [Fact]
    public async Task MalformedPacketsAreIgnored()
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        udp.Connect(IPAddress.Loopback, Alternative.Port);

        var clientKey = SeedKey.NewEncryption().GetEncryptionPublicKey();
        var wrongHash = CreatePacketArray(1, new PingPacket("wrong hash"));
        wrongHash[HashOffset] ^= 1;
        var wrongConnect = CreatePacketArray(2, new ConnectPacket(clientKey, Alternative.PublicKey.GetHashCode() + 1, default));
        var brokenConnect = CreatePacketArray(3, new ConnectPacket(clientKey, Alternative.PublicKey.GetHashCode(), default));
        brokenConnect.AsSpan(ContentOffset).Fill(0xc1);
        WriteHash(brokenConnect);
        var brokenPunch = CreatePacketArray(4, new PunchPacket(default, new(0, (IPEndPoint)udp.Client.LocalEndPoint!)));
        brokenPunch.AsSpan(ContentOffset).Fill(0xc1);
        WriteHash(brokenPunch);
        var openSesami = CreatePacketArray(5, new OpenSesamiPacket());
        var unknownType = ChangeType(CreatePacketArray(6, new PingPacket()), 100);
        var unexpectedResponse = CreatePacketArray(7, new PingPacketResponse(default, "unexpected", 0));
        var geneWithoutConnection = ChangeType(CreatePacketArray(8, new PingPacket()), (ushort)PacketType.Protected);
        var outOfRange = ChangeType(CreatePacketArray(9, new PingPacket()), 600);
        var unknownRelay = CreatePacketArray(10, new PingPacket());
        unknownRelay[2] = 0xff; // The destination relay does not exist.
        var relayPing = CreatePacketArray(11, new PingRelayPacket()); // Answered only by an allocated relay.

        byte[][] malformed = [new byte[ContentOffset], new byte[NetConstants.MaxPacketLength + 1], wrongHash, wrongConnect, brokenConnect, brokenPunch, openSesami, unknownType, unexpectedResponse, geneWithoutConnection, outOfRange, unknownRelay, relayPing,];
        foreach (var x in malformed)
        {
            await udp.SendAsync(x, TestContext.Current.CancellationToken);
        }

        // The packets are processed in order, so the first and only response belongs to this valid packet.
        await udp.SendAsync(CreatePacketArray(42, new PingPacket("valid")), TestContext.Current.CancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var received = (await udp.ReceiveAsync(timeout.Token)).Buffer;
        Assert.Equal((ushort)PacketType.PingResponse, BitConverter.ToUInt16(received, TypeOffset));
        Assert.Equal(42UL, BitConverter.ToUInt64(received, IdOffset));
        await Task.Delay(30, TestContext.Current.CancellationToken);
        Assert.Equal(0, udp.Available);
    }

    [Fact]
    public async Task ShortDatagramsAreReturnedForHealthChecksWithinALimit()
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        udp.Connect(IPAddress.Loopback, Alternative.Port);

        // Answer every datagram with the same datagram, as another node does. The exchange must not continue forever.
        byte[] data = [1, 2, 3];
        var count = 0;
        while (count < 1_000)
        {
            await udp.SendAsync(data, TestContext.Current.CancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(300));
            try
            {
                data = (await udp.ReceiveAsync(timeout.Token)).Buffer;
            }
            catch (OperationCanceledException)
            {
                break;
            }

            Assert.Equal([1, 2, 3], data);
            count++;
        }

        Assert.InRange(count, 1, 200); // At most two intervals.
    }

    [Fact]
    public async Task ServerFunctionCanBeDisabled()
    {
        using var settings = new RetrySettings(this.Terminal.PacketTerminal);
        this.NetBase.NetOptions.EnableServer = false;
        try
        {
            Assert.Null(await this.Terminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse));
        }
        finally
        {
            this.NetBase.NetOptions.EnableServer = true;
        }

        // The handshake is addressed to another key.
        Assert.Null(await this.Terminal.Connect(new(Alternative.NetAddress, SeedKey.NewEncryption().GetEncryptionPublicKey()), Connection.ConnectMode.NoReuse));
    }

    [Fact]
    public async Task ConnectionRequestsAreValidated()
    {
        var node = Alternative.NetNode;

        // Relay connections: an address behind a relay, no endpoint of the family, and a wrong circuit depth.
        Assert.Null(await this.Terminal.ConnectForRelay(new(new NetAddress(1, node.Address), node.PublicKey), false, 0));
        Assert.Null(await this.Terminal.ConnectForRelay(node, false, 0, EndpointResolution.Ipv6));
        Assert.Null(await this.Terminal.ConnectForRelay(node, false, 1));
        Assert.Null(await this.Terminal.ConnectForRelay(node, false, -1));
        Assert.Null(await this.Terminal.ConnectForRelay(node, true, 1));

        // Ordinary connections: no endpoint of the family, no reusable connection, and no relay circuit.
        Assert.Null(await this.Terminal.Connect(node, Connection.ConnectMode.NoReuse, 0, EndpointResolution.Ipv6));
        Assert.Null(await this.Terminal.Connect(new(node.Address, SeedKey.NewEncryption().GetEncryptionPublicKey()), Connection.ConnectMode.ReuseOnly));
        Assert.Null(await this.Terminal.Connect(node, Connection.ConnectMode.NoReuse, 1));

        // A handshake with a node that does not answer.
        using var settings = new RetrySettings(this.Terminal.PacketTerminal);
        Assert.Null(await this.Terminal.Connect(new(new(IPAddress.Loopback, 1), node.PublicKey)));
        Assert.Null(await this.Terminal.ConnectForRelay(new(new(IPAddress.Loopback, 1), node.PublicKey), false, 0));
    }

    private static byte[] CreatePacketArray<TPacket>(ulong packetId, TPacket packet)
        where TPacket : IPacket, ITinyhandSerializable<TPacket>
    {
        PacketTerminal.CreatePacket(packetId, packet, out var rentMemory);
        var array = rentMemory.Span.ToArray();
        rentMemory.Return();
        return array;
    }

    private static byte[] ChangeType(byte[] packet, ushort type)
    {
        BitConverter.TryWriteBytes(packet.AsSpan(TypeOffset), type);
        WriteHash(packet);
        return packet;
    }

    private static void WriteHash(Span<byte> packet)
        => BitConverter.TryWriteBytes(packet.Slice(HashOffset), (uint)XxHash3.Hash64(packet.Slice(TypeOffset)));

    private Task<(NetResult Result, TReceive? Value, int RttMics)> Send<TSend, TReceive>(TSend packet)
        where TSend : IPacket, ITinyhandSerializable<TSend>
        where TReceive : IPacket, ITinyhandSerializable<TReceive>
        => this.Terminal.PacketTerminal.SendAndReceive<TSend, TReceive>(Alternative.NetAddress, packet, 0, TestContext.Current.CancellationToken);

    private PacketTerminal CreatePacketTerminal(NetTerminal terminal)
        => new(this.NetBase, terminal, this.fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>().RootLogService.GetLogger<PacketTerminal>());

    private sealed class RetrySettings : IDisposable
    {// Shortens the retry procedure, so that an unanswered request ends soon.
        private readonly PacketTerminal terminal;
        private readonly long timeoutMics;
        private readonly int maxResendCount;

        public RetrySettings(PacketTerminal terminal)
        {
            this.terminal = terminal;
            this.timeoutMics = terminal.RetransmissionTimeoutMics;
            this.maxResendCount = terminal.MaxResendCount;
            terminal.RetransmissionTimeoutMics = 60_000;
            terminal.MaxResendCount = 1;
        }

        public void Dispose()
        {
            this.terminal.RetransmissionTimeoutMics = this.timeoutMics;
            this.terminal.MaxResendCount = this.maxResendCount;
        }
    }

    private sealed class StandaloneTerminal : IDisposable
    {// A terminal that has not been started.
        public StandaloneTerminal(IServiceProvider provider, NetBase netBase, NetStats netStats)
        {
            this.Terminal = new(provider.GetRequiredService<UnitContext>(), provider.GetRequiredService<LogUnit>(), netBase, netStats, new NoRelayControl());
        }

        public NetTerminal Terminal { get; }

        public void Dispose()
            => this.Terminal.ExecutionGroup.RequestTermination();
    }
}
