// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using Arc.Collections;
using Microsoft.Extensions.DependencyInjection;
using Netsphere;
using Netsphere.Core;
using Netsphere.Crypto;
using Netsphere.Packet;
using Netsphere.Relay;
using Xunit;

namespace xUnitTest.NetsphereTest;

[Collection(NetFixtureCollection.Name)]
public class RelayReviewTest
{
    private readonly NetFixture fixture;

    public RelayReviewTest(NetFixture fixture) => this.fixture = fixture;

    [Fact]
    public async Task InvalidRelayAssignmentsAreRejected()
    {
        using var connection = this.CreateConnection();
        var circuit = new RelayCircuit(this.fixture.NetUnit.NetTerminal, false);
        var block = circuit.NewAssignRelayBlock();

        // The failure of the relay server is returned as it is.
        Assert.Equal(RelayResult.RelayExchangeLimit, await circuit.AddRelay(block, CreateResponse(1, 2, RelayResult.RelayExchangeLimit), connection));
        Assert.Equal(RelayResult.InvalidEndpoint, await circuit.AddRelay(block, CreateResponse(0, 2), connection));
        Assert.Equal(RelayResult.InvalidEndpoint, await circuit.AddRelay(block, CreateResponse(1, 0), connection));
        Assert.Equal(RelayResult.InvalidEndpoint, await circuit.AddRelay(block, CreateResponse(1, 1), connection));

        var shortKey = circuit.NewAssignRelayBlock();
        typeof(AssignRelayBlock).GetProperty(nameof(AssignRelayBlock.InnerKeyAndNonce))!.SetValue(shortKey, new byte[AssignRelayBlock.KeyAndNonceSize - 1]);
        Assert.Equal(RelayResult.InvalidEndpoint, await circuit.AddRelay(shortKey, CreateResponse(1, 2), connection));

        // The relay server reports another address.
        var other = new NetNode(new NetAddress(IPAddress.Loopback, 54321), Alternative.NetNode.PublicKey);
        Assert.Equal(RelayResult.InvalidEndpoint, await circuit.AddRelay(block, new(RelayResult.Success, 1, 2, 100, 1000, other), connection));

        // A relay server that is itself behind a relay.
        var endpoint = connection.DestinationEndpoint;
        connection.DestinationEndpoint = new(3, endpoint.EndPoint);
        Assert.Equal(RelayResult.InvalidEndpoint, await circuit.AddRelay(block, CreateResponse(1, 2), connection));
        connection.DestinationEndpoint = endpoint;

        Assert.Equal(0, circuit.NumberOfRelays);
        Assert.Equal(string.Empty, circuit.UnsafeToString());
        var same = new NetNode(new NetAddress(endpoint.EndPoint!.Address, (ushort)endpoint.EndPoint.Port), Alternative.NetNode.PublicKey);
        Assert.Equal(RelayResult.Success, await circuit.AddRelay(block, new(RelayResult.Success, 1, 2, 100, 1000, same), connection));
        Assert.Equal(1, circuit.NumberOfRelays);
        Assert.Contains("In:1 Out:2", circuit.UnsafeToString());
        Assert.True(circuit.TryGetOutermostAddress(out var address));
        Assert.Equal(new NetAddress(2, same.Address), address);
        await circuit.Close();
        Assert.Equal(0, circuit.NumberOfRelays);
        Assert.False(circuit.TryGetOutermostAddress(out _));
    }

    [Theory]
    [InlineData(false, 5)]
    [InlineData(true, 1)]
    public void TheNumberOfRelaysInACircuitIsLimited(bool incoming, int limit)
    {
        var circuit = new RelayCircuit(this.fixture.NetUnit.NetTerminal, incoming);
        Assert.Equal(incoming ? "Incoming" : "Outgoing", circuit.KindText);
        var nodes = GetField<RelayNode.GoshujinClass>(circuit, "relayNodes");
        var next = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 30000));
        var connections = new List<ClientConnection>();
        for (var i = 0; i < limit; i++)
        {
            Assert.Equal(RelayResult.Success, circuit.CanAddRelay((ushort)(100 + i), next));
            var connection = this.CreateConnection();
            connections.Add(connection);
            nodes.Add(new(circuit.NewAssignRelayBlock(), CreateResponse((ushort)(100 + i), (ushort)(200 + i)), connection));
            if (i + 1 < limit)
            {
                Assert.Equal(RelayResult.DuplicateRelayId, circuit.CanAddRelay((ushort)(100 + i), next));
            }
        }

        Assert.Equal(RelayResult.SerialRelayLimit, circuit.CanAddRelay(500, next));
        Assert.Equal(RelayResult.InvalidEndpoint, circuit.CanAddRelay(500, new(7, next.EndPoint)));
        connections.ForEach(x => x.Dispose());
    }

    [Fact]
    public void RelayExchangesAreLimited()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var agent = new RelayAgent(new LimitedRelayControl(), terminal);
        using var client = this.CreateConnection();
        using var first = new ServerConnection(client);
        using var second = new ServerConnection(client);
        var shortKey = new AssignRelayBlock(false, false);
        typeof(AssignRelayBlock).GetProperty(nameof(AssignRelayBlock.InnerKeyAndNonce))!.SetValue(shortKey, Array.Empty<byte>());
        Assert.Equal(RelayResult.InvalidEndpoint, agent.AddExchange(first, shortKey, out var inner, out var outer));
        Assert.Equal((0, 0), (inner, outer));

        Assert.Equal(RelayResult.Success, agent.AddExchange(first, new(false, false), out inner, out outer, 1_000));
        Assert.NotEqual(inner, outer);
        Assert.Equal(RelayResult.DuplicateEndpoint, agent.AddExchange(first, new(false, false), out _, out _));
        Assert.Equal(RelayResult.RelayExchangeLimit, agent.AddExchange(second, new(false, false), out var inner2, out var outer2));
        Assert.Equal((0, 0), (inner2, outer2));
        Assert.Equal(1, agent.NumberOfExchanges);
        Assert.Contains($"[{inner}]{first.DestinationEndpoint} - [{outer}]", agent.ToString());

        // The points never exceed the maximum, and never fall below zero.
        Assert.Equal(100, agent.ProcessPingRelay(inner)!.RelayPoint);
        Assert.Equal(0, agent.AddRelayPoint((ushort)(inner ^ outer ^ 1), 10));
        Assert.Equal(0, agent.AddRelayPoint(inner, 1));
        Assert.Equal(-30, agent.AddRelayPoint(inner, -30));
        Assert.Equal(20, agent.AddRelayPoint(outer, 20));
        Assert.Equal(10, agent.AddRelayPoint(inner, long.MaxValue));
        Assert.Equal(-100, agent.AddRelayPoint(inner, long.MinValue));
        Assert.Equal(0, agent.AddRelayPoint(inner, -1));
        Assert.Null(agent.ProcessPingRelay((ushort)(inner ^ outer ^ 1)));

        agent.Stop();
        Assert.Equal(0, agent.NumberOfExchanges);
        Assert.Equal(string.Empty, agent.ToString());
        Assert.Equal(RelayResult.ConnectionFailure, agent.AddExchange(second, new(false, false), out _, out _));
    }

    [Fact]
    public async Task RelaySetupRequiresAnExchange()
    {
        using var connection = await this.fixture.NetUnit.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);
        var endpoint = new NetEndpoint(1, new IPEndPoint(IPAddress.Loopback, 23456));
        foreach (var block in new SetupRelayBlock[]
        {
            new(endpoint, new byte[AssignRelayBlock.KeyAndNonceSize]), // This connection has no exchange.
            new(endpoint, new byte[1]),
            new(new(0, endpoint.EndPoint), new byte[AssignRelayBlock.KeyAndNonceSize]),
            new(default, new byte[AssignRelayBlock.KeyAndNonceSize]),
        })
        {
            var response = await connection.SendAndReceive<SetupRelayBlock, SetupRelayResponse>(block, SetupRelayBlock.DataId, TestContext.Current.CancellationToken);
            Assert.Equal(NetResult.Success, response.Result);
            Assert.Equal(RelayResult.InvalidEndpoint, response.Value!.Result);
        }

        var invalid = await connection.SendAndReceive<string, SetupRelayResponse>("invalid", SetupRelayBlock.DataId, TestContext.Current.CancellationToken);
        Assert.Equal(NetResult.DeserializationFailed, invalid.Result);
        Assert.Equal(43, await connection.GetService<IBasicService>().IncrementInt(42));
    }

    [Fact]
    public async Task IncomingCircuitsKeepTheirRelayAlive()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var seedKey = SeedKey.NewSignature();
        Assert.IsType<CertificateRelayControl>(terminal.RelayControl).SetCertificatePublicKey(seedKey.GetSignaturePublicKey());
        using var connection = await terminal.ConnectForRelay(Alternative.NetNode, true, 0, EndpointResolution.Ipv4);
        Assert.NotNull(connection);
        var circuit = terminal.IncomingCircuit;
        try
        {
            // A token signed by another key.
            var block = circuit.NewAssignRelayBlock();
            var token = new CertificateToken<AssignRelayBlock>(block);
            connection.SignWithSalt(token, SeedKey.NewSignature());
            var assignment = await connection.SendAndReceive<CertificateToken<AssignRelayBlock>, AssignRelayResponse>(token, 0, TestContext.Current.CancellationToken);
            Assert.Equal(NetResult.NotAuthenticated, assignment.Result);

            connection.SignWithSalt(token, seedKey);
            assignment = await connection.SendAndReceive<CertificateToken<AssignRelayBlock>, AssignRelayResponse>(token, 0, TestContext.Current.CancellationToken);
            Assert.Equal(NetResult.Success, assignment.Result);
            Assert.Equal(RelayResult.Success, await circuit.AddRelay(block, assignment.Value!, connection));

            var agent = this.fixture.NetUnit.Alternative!.RelayAgent;
            var point = agent.ProcessPingRelay(assignment.Value!.InnerRelayId)!.RelayPoint;
            typeof(RelayCircuit).GetField("lastPingMics", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(circuit, Mics.FastSystem - Mics.FromMinutes(2));
            await circuit.Maintain(TestContext.Current.CancellationToken);
            var pinged = agent.ProcessPingRelay(assignment.Value.InnerRelayId)!.RelayPoint;
            Assert.True(pinged < point);

            // Not yet.
            await circuit.Maintain(TestContext.Current.CancellationToken);
            Assert.Equal(pinged, agent.ProcessPingRelay(assignment.Value.InnerRelayId)!.RelayPoint);
            Assert.Contains("RelayPoint", await circuit.UnsafeDetailedToString());
        }
        finally
        {
            await circuit.Close();
        }
    }

    [Theory]
    [InlineData(false, RelayResult.InvalidEndpoint, 1)]
    [InlineData(true, RelayResult.ConnectionFailure, 0)]
    public async Task ARelayIsNotAddedWhenThePreviousRelayFails(bool close, RelayResult expected, int numberOfRelays)
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var seedKey = SeedKey.NewSignature();
        Assert.IsType<CertificateRelayControl>(terminal.RelayControl).SetCertificatePublicKey(seedKey.GetSignaturePublicKey());
        var circuit = terminal.OutgoingCircuit;
        var agent = this.fixture.NetUnit.Alternative!.RelayAgent;
        try
        {
            using var first = await terminal.ConnectForRelay(Alternative.NetNode, false, 0);
            var (block, response) = await Assign(first);
            Assert.Equal(RelayResult.Success, await circuit.AddRelay(block, response, first!));
            using var second = await terminal.ConnectForRelay(Alternative.NetNode, false, 1);
            var (block2, response2) = await Assign(second);
            if (close)
            {// The result of the setup is unknown, so the circuit cannot be used anymore.
                first!.CloseInternal();
            }
            else
            {// The relay server knows the connection but not its exchange.
                var items = GetField<RelayExchange.GoshujinClass>(agent, "items");
                using (items.LockObject.EnterScope())
                {
                    items.RelayIdChain.FindFirst(response.InnerRelayId)!.ServerConnection.InnerRelayId = 0;
                }
            }

            Assert.Equal(expected, await circuit.AddRelay(block2, response2, second!));
            Assert.Equal(numberOfRelays, circuit.NumberOfRelays);
        }
        finally
        {
            await circuit.Close();
        }

        Assert.Equal(0, circuit.NumberOfRelays);

        async Task<(AssignRelayBlock Block, AssignRelayResponse Response)> Assign(ClientConnection? connection)
        {
            Assert.NotNull(connection);
            var block = circuit.NewAssignRelayBlock();
            var token = new CertificateToken<AssignRelayBlock>(block);
            connection.SignWithSalt(token, seedKey);
            var r = await connection.SendAndReceive<CertificateToken<AssignRelayBlock>, AssignRelayResponse>(token, 0, TestContext.Current.CancellationToken);
            Assert.Equal((NetResult.Success, RelayResult.Success), (r.Result, r.Value!.Result));
            return (block, r.Value);
        }
    }

    [Fact]
    public async Task NodesBehindAnIncomingRelayAreReachable()
    {// Client -> Relay (NetTerminal) -> Node (Alternative)
        var relay = this.fixture.NetUnit.NetTerminal;
        var node = this.fixture.NetUnit.Alternative!;
        var seedKey = SeedKey.NewSignature();
        Assert.IsType<CertificateRelayControl>(relay.RelayControl).SetCertificatePublicKey(seedKey.GetSignaturePublicKey());
        var relayNode = new NetNode(new NetAddress(IPAddress.Loopback, (ushort)this.fixture.NetUnit.NetBase.NetOptions.Port), relay.NodePublicKey);
        var circuit = node.IncomingCircuit;
        circuit.AllowUnknownIncoming = true;
        var client = new NetUnit.Builder().Build();
        await client.Run(new NetOptions(), true);
        try
        {
            using (var connection = await node.ConnectForRelay(relayNode, true, 0, EndpointResolution.Ipv4))
            {
                Assert.NotNull(connection);
                var block = circuit.NewAssignRelayBlock();
                var token = new CertificateToken<AssignRelayBlock>(block);
                connection.SignWithSalt(token, seedKey);
                var assignment = await connection.SendAndReceive<CertificateToken<AssignRelayBlock>, AssignRelayResponse>(token, 0, TestContext.Current.CancellationToken);
                Assert.Equal(NetResult.Success, assignment.Result);
                Assert.Equal(RelayResult.Success, await circuit.AddRelay(block, assignment.Value!, connection));
            }

            Assert.True(circuit.TryGetOutermostAddress(out var address));
            var terminal = client.Context.ServiceProvider.GetRequiredService<NetUnit>().NetTerminal;
            var ping = await terminal.PacketTerminal.SendAndReceive<PingPacket, PingPacketResponse>(address, new("test"), 0, TestContext.Current.CancellationToken);
            Assert.Equal(NetResult.Success, ping.Result);

            await Task.Delay(50, TestContext.Current.CancellationToken); // Restricted interval
            using var direct = await terminal.Connect(new NetNode(address, node.NodePublicKey), Connection.ConnectMode.NoReuse);
            Assert.NotNull(direct);
            Assert.Equal(43, await direct.GetService<IBasicService>().IncrementInt(42).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        }
        finally
        {
            circuit.AllowUnknownIncoming = false;
            await circuit.Close();
            await client.Terminate();
        }
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, false, false)]
    [InlineData(false, true, true, true)]
    public void UnknownSendersNeedPermission(bool allowUnknown, bool allowOpenSesami, bool openSesami, bool accepted)
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        using var client = this.CreateConnection();
        using var server = new ServerConnection(client);
        var agent = new RelayAgent(terminal.RelayControl, terminal);
        var queue = GetField<ConcurrentQueue<NetSender.Item>>(agent, "sendItems");
        try
        {
            Assert.Equal(RelayResult.Success, agent.AddExchange(server, new(allowOpenSesami, allowUnknown), out _, out var outer, 10));
            var remote = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 23456));
            Send(remote);
            Assert.Equal(accepted ? 1 : 0, queue.Count);
            if (allowUnknown)
            {// Only one packet is accepted in the restricted interval.
                Send(remote);
                Assert.Single(queue);

                // A known sender is not limited, until it is restricted again.
                agent.GetEndPoint_NotThreadSafe(new(remote), RelayAgent.EndpointOperation.SetUnrestricted);
                Send(remote);
                Send(remote);
                Assert.Equal(3, queue.Count);
                agent.GetEndPoint_NotThreadSafe(new(remote), RelayAgent.EndpointOperation.SetRestricted);
                Send(remote);
                Assert.Equal(3, queue.Count);
            }

            void Send(NetEndpoint source)
            {
                BytePool.RentedMemory packet;
                if (openSesami)
                {
                    PacketTerminal.CreatePacket(1, new OpenSesamiPacket(), out packet);
                }
                else
                {
                    PacketTerminal.CreatePacket(1, new PingPacket("test"), out packet);
                }

                BitConverter.TryWriteBytes(packet.Span.Slice(sizeof(ushort)), outer);
                Assert.False(agent.ProcessRelay(source, outer, packet, out _));
                packet.Return();
            }
        }
        finally
        {
            agent.Stop();
        }
    }

    [Fact]
    public void InvalidRelayedPacketsAreDiscarded()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        using var client = this.CreateConnection();
        using var server = new ServerConnection(client);
        var agent = new RelayAgent(terminal.RelayControl, terminal);
        var block = new AssignRelayBlock(false, false);
        Assert.Equal(RelayResult.Success, agent.AddExchange(server, block, out var inner, out var outer, 10));
        var nodes = new RelayNode.GoshujinClass();
        nodes.Add(new(block, CreateResponse(inner, outer), client));
        var key = new RelayKey(nodes);
        var queue = GetField<ConcurrentQueue<NetSender.Item>>(agent, "sendItems");
        var source = server.DestinationEndpoint;
        PacketTerminal.CreatePacket(1, new PingPacket("test"), out var content);

        // Lengths
        Assert.False(agent.ProcessRelay(source, inner, default, out _));
        Assert.False(agent.ProcessRelay(source, inner, content.Slice(0, PacketHeader.Length - 1), out _));

        // A packet to the relay itself.
        var packet = Encrypt(NetAddress.Relay);
        Assert.False(agent.ProcessRelay(source, (ushort)(inner ^ outer ^ 1), packet, out _));
        Assert.False(agent.ProcessRelay(new(0, new IPEndPoint(IPAddress.Loopback, 1111)), inner, packet, out _));
        Assert.True(agent.ProcessRelay(source, inner, packet, out var decrypted));
        Assert.Equal(content.Length, decrypted.Length);
        Assert.Equal(9, agent.ProcessPingRelay(inner)!.RelayPoint);
        packet.Return();

        // Tampered with
        packet = Encrypt(NetAddress.Relay);
        packet.Span[^1] ^= 1;
        Assert.False(agent.ProcessRelay(source, inner, packet, out _));
        packet.Return();

        // To another node
        var destination = new NetAddress(IPAddress.Loopback, 34567);
        packet = Encrypt(destination);
        Assert.False(agent.ProcessRelay(source, inner, packet, out _));
        packet.Return();
        Assert.True(queue.TryDequeue(out var item));
        Assert.Equal(34567, item.EndPoint!.Port);
        Assert.Equal(content.Span.Slice(4).ToArray(), item.MemoryOwner.Span.Slice(4).ToArray());
        item.MemoryOwner.Return();

        // After an outer relay has been set, only that relay sends to other nodes.
        var exchange = GetField<RelayExchange.GoshujinClass>(agent, "items").RelayIdChain.FindFirst(inner)!;
        exchange.OuterEndpoint = new(9, new IPEndPoint(IPAddress.Loopback, 45678));
        packet = Encrypt(destination);
        Assert.False(agent.ProcessRelay(source, inner, packet, out _));
        packet.Return();
        Assert.Empty(queue);
        PacketTerminal.CreatePacket(1, new PingPacket("test"), out packet);
        Assert.False(agent.ProcessRelay(new(0, new IPEndPoint(IPAddress.Loopback, 1111)), outer, packet, out _));
        Assert.Empty(queue);

        agent.Stop();
        Assert.False(agent.ProcessRelay(source, inner, packet, out _));
        packet.Return();
        content.Return();

        BytePool.RentedMemory Encrypt(NetAddress address)
        {
            Assert.True(key.TryEncrypt(address == NetAddress.Relay ? -1 : 1, address, content.Span, out var encrypted, out var endpoint));
            Assert.Equal(new(inner, source.EndPoint), endpoint);
            return encrypted;
        }
    }

    [Fact]
    public void RelayKeysRejectInvalidPackets()
    {
        using var client = this.CreateConnection();
        var block = new AssignRelayBlock(false, false);
        var nodes = new RelayNode.GoshujinClass();
        nodes.Add(new(block, CreateResponse(1, 2), client));
        var key = new RelayKey(nodes);
        var content = new byte[100];

        // The number of relays and the length.
        Assert.False(key.TryEncrypt(0, NetAddress.Relay, content, out _, out _));
        Assert.False(key.TryEncrypt(2, NetAddress.Relay, content, out _, out _));
        Assert.False(key.TryEncrypt(-2, NetAddress.Relay, content, out _, out _));
        Assert.False(key.TryEncrypt(int.MinValue, NetAddress.Relay, content, out _, out _));
        Assert.False(key.TryEncrypt(1, NetAddress.Relay, new byte[PacketHeader.Length - 1], out _, out _));
        Assert.False(key.TryEncrypt(1, NetAddress.Relay, new byte[NetConstants.MaxPacketLength], out _, out _));
        Assert.False(new RelayKey().TryEncrypt(1, NetAddress.Relay, content, out _, out _));

        Assert.True(key.TryEncrypt(1, NetAddress.Relay, content, out var encrypted, out var endpoint));
        Assert.Equal(key.FirstEndpoint, endpoint);
        var memory = encrypted;
        Assert.False(key.TryDecrypt(new(1, new IPEndPoint(IPAddress.Loopback, 1111)), ref memory, out _, out _));
        Assert.False(new RelayKey().TryDecrypt(endpoint, ref memory, out _, out _));
        BytePool.RentedMemory empty = default;
        Assert.False(key.TryDecrypt(endpoint, ref empty, out _, out _));
        memory = encrypted.Slice(0, 20);
        Assert.False(key.TryDecrypt(endpoint, ref memory, out _, out var relayNumber));
        Assert.Equal(0, relayNumber);
        encrypted.Return();
    }

    private static AssignRelayResponse CreateResponse(ushort inner, ushort outer, RelayResult result = RelayResult.Success)
        => new(result, inner, outer, 100, 1000, null);

    private static T GetField<T>(object instance, string name)
        => (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

    private ClientConnection CreateConnection()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var connection = new ClientConnection(terminal.PacketTerminal, terminal.ConnectionTerminal, 12345, Alternative.NetNode, new(0, new IPEndPoint(IPAddress.Loopback, 12345)));
        connection.Initialize(new ConnectionAgreement(), new byte[Connection.EmbryoSize]);
        return connection;
    }

    private sealed class LimitedRelayControl : IRelayControl
    {
        public int MaxRelayExchanges => 1;

        public long DefaultRelayRetensionMics => Mics.FromMinutes(1);

        public long DefaultMaxRelayPoint => 100;

        public long DefaultRestrictedIntervalMics => 0;
    }
}
