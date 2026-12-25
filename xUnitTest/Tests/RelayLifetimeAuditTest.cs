// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using Arc.Collections;
using Netsphere;
using Netsphere.Core;
using Netsphere.Crypto;
using Netsphere.Packet;
using Netsphere.Relay;
using Netsphere.Stats;
using Xunit;

namespace xUnitTest.NetsphereTest;

[Collection(NetFixtureCollection.Name)]
public class RelayLifetimeAuditTest
{
    private const int PacketTypeOffset = 8; // Relay ids (4) and checksum (4).
    private const ushort InnerPort = 12345; // The node that owns the relay, and the relay as seen from it.

    private readonly NetFixture fixture;

    public RelayLifetimeAuditTest(NetFixture fixture) => this.fixture = fixture;

    #region Keep-alive

    [Fact]
    public void PacketsOfTheOwnerKeepTheControlConnectionOfAnExchangeAlive()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        using var client = this.CreateClient();
        using var server = this.CreateServer();
        var agent = new RelayAgent(terminal.RelayControl, terminal);
        try
        {
            var block = new AssignRelayBlock(false, false);
            Assert.Equal(RelayResult.Success, agent.AddExchange(server, block, out var inner, out var outer, 10));
            var key = CreateKey(block, inner, outer, client);
            var owner = server.DestinationEndpoint;
            var stale = Mics.FastSystem - Mics.FromMinutes(10);
            server.LastEventMics = stale;

            // Packets from other nodes are not authenticated, so they do not show that the owner is alive.
            var remote = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 23456));
            agent.GetEndPoint_NotThreadSafe(new(remote), RelayAgent.EndpointOperation.SetUnrestricted);
            Assert.False(SendFromOutside(agent, remote, outer));
            Assert.Single(GetQueue(agent));
            Assert.Equal(stale, server.LastEventMics);

            // Neither do packets from another endpoint, or packets that fail the authentication.
            var packet = Encrypt(key, NetAddress.Relay);
            Assert.False(agent.ProcessRelay(remote, inner, packet, out _));
            packet.Span[^1] ^= 1;
            Assert.False(agent.ProcessRelay(owner, inner, packet, out _));
            packet.Return();
            Assert.Equal(stale, server.LastEventMics);

            // A packet to the relay itself, like the ping of an incoming circuit.
            packet = Encrypt(key, NetAddress.Relay);
            Assert.True(agent.ProcessRelay(owner, inner, packet, out _));
            packet.Return();
            Assert.True(server.LastEventMics > stale);

            // A packet that the relay forwards to another node.
            server.LastEventMics = stale;
            packet = Encrypt(key, new NetAddress(IPAddress.Loopback, 34567));
            Assert.False(agent.ProcessRelay(owner, inner, packet, out _));
            packet.Return();
            Assert.Equal(2, GetQueue(agent).Count);
            Assert.True(server.LastEventMics > stale);
        }
        finally
        {
            agent.Stop();
        }
    }

    [Fact]
    public async Task PacketsFromTheRelayKeepTheControlConnectionsOfACircuitAlive()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        using var client = this.CreateClient();
        using var server = this.CreateServer();
        var agent = new RelayAgent(terminal.RelayControl, terminal);
        var circuit = new RelayCircuit(terminal, false);
        try
        {
            var block = circuit.NewAssignRelayBlock();
            Assert.Equal(RelayResult.Success, agent.AddExchange(server, block, out var inner, out var outer, 10));
            Assert.Equal(RelayResult.Success, await circuit.AddRelay(block, new(RelayResult.Success, inner, outer, 10, Mics.FromMinutes(5), null), client));
            var remote = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 23456));
            agent.GetEndPoint_NotThreadSafe(new(remote), RelayAgent.EndpointOperation.SetUnrestricted);
            var stale = Mics.FastSystem - Mics.FromMinutes(10);
            client.LastEventMics = stale;

            // A circuit without traffic is not refreshed, so that it still expires.
            circuit.Clean();
            Assert.Equal(stale, client.LastEventMics);

            // Sending does not show that the relay is alive.
            Encrypt(circuit.RelayKey, NetAddress.Relay).Return();
            circuit.Clean();
            Assert.Equal(stale, client.LastEventMics);

            // Nor does a packet that does not come from the relay.
            Assert.False(Receive(new(inner, new IPEndPoint(IPAddress.Loopback, 23457))));
            circuit.Clean();
            Assert.Equal(stale, client.LastEventMics);

            Assert.True(Receive(circuit.RelayKey.FirstEndpoint));
            circuit.Clean();
            Assert.True(client.LastEventMics > stale);

            // One received packet refreshes the connection once.
            client.LastEventMics = stale;
            circuit.Clean();
            Assert.Equal(stale, client.LastEventMics);

            bool Receive(NetEndpoint source)
            {// The relay forwards a packet of another node to the owner of the circuit.
                Assert.False(SendFromOutside(agent, remote, outer));
                Assert.True(GetQueue(agent).TryDequeue(out var item));
                var packet = item.MemoryOwner;
                try
                {
                    return circuit.RelayKey.TryDecrypt(source, ref packet, out _, out _);
                }
                finally
                {
                    item.MemoryOwner.Return();
                }
            }
        }
        finally
        {
            await circuit.Close();
            agent.Stop();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyACircuitWithoutTrafficExpiresWithItsControlConnection(bool traffic)
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var connections = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, terminal);
        using var client = this.CreateClient(connections);
        GetField<ClientConnection.GoshujinClass>(connections, "clientConnections").Add(client);
        using var server = this.CreateServer();
        var agent = new RelayAgent(terminal.RelayControl, terminal);
        var circuit = new RelayCircuit(terminal, false);
        try
        {
            var block = circuit.NewAssignRelayBlock();
            var retention = terminal.RelayControl.DefaultRelayRetensionMics;
            Assert.Equal(RelayResult.Success, agent.AddExchange(server, block, out var inner, out var outer, 10));
            Assert.Equal(RelayResult.Success, await circuit.AddRelay(block, new(RelayResult.Success, inner, outer, 10, retention, null), client));
            Assert.Equal(retention, client.Agreement.MinimumConnectionRetentionMics);

            // The assignment was the last use of the control connection itself.
            client.LastEventMics = Mics.FastSystem - retention - Mics.FromMinutes(1);
            if (traffic)
            {// A packet of another node arrives through the relay.
                var remote = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 23456));
                agent.GetEndPoint_NotThreadSafe(new(remote), RelayAgent.EndpointOperation.SetUnrestricted);
                Assert.False(SendFromOutside(agent, remote, outer));
                Assert.True(GetQueue(agent).TryDequeue(out var item));
                var packet = item.MemoryOwner;
                try
                {
                    Assert.True(circuit.RelayKey.TryDecrypt(circuit.RelayKey.FirstEndpoint, ref packet, out _, out _));
                }
                finally
                {
                    item.MemoryOwner.Return();
                }
            }

            // The periodic tasks of a terminal.
            circuit.Clean();
            connections.Clean();
            circuit.Clean();
            Assert.Equal(traffic, client.IsOpen);
            Assert.Equal(traffic ? 1 : 0, circuit.NumberOfRelays);
        }
        finally
        {
            await circuit.Close();
            agent.Stop();
            connections.CloseInternal(client, false);
        }
    }

    [Fact]
    public async Task ThePingOfAnIncomingCircuitKeepsBothControlConnectionsAlive()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var seedKey = SeedKey.NewSignature();
        Assert.IsType<CertificateRelayControl>(terminal.RelayControl).SetCertificatePublicKey(seedKey.GetSignaturePublicKey());
        using var connection = await terminal.ConnectForRelay(Alternative.NetNode, true, 0, EndpointResolution.Ipv4);
        Assert.NotNull(connection);
        var circuit = terminal.IncomingCircuit;
        try
        {
            var block = circuit.NewAssignRelayBlock();
            var token = new CertificateToken<AssignRelayBlock>(block);
            connection.SignWithSalt(token, seedKey);
            var assignment = await connection.SendAndReceive<CertificateToken<AssignRelayBlock>, AssignRelayResponse>(token, 0, TestContext.Current.CancellationToken);
            Assert.Equal(NetResult.Success, assignment.Result);
            Assert.Equal(RelayResult.Success, await circuit.AddRelay(block, assignment.Value!, connection));
            var server = GetExchange(this.fixture.NetUnit.Alternative!.RelayAgent, assignment.Value!.InnerRelayId).ServerConnection;

            // Wait for the acknowledgements of the assignment. Afterwards nothing is exchanged on the control connection itself.
            await Task.Delay(200, TestContext.Current.CancellationToken);
            var stale = Mics.FastSystem - Mics.FromMinutes(1); // Within the retention, so that the cleanup of the fixture does not close the connections.
            connection.LastEventMics = stale;
            server.LastEventMics = stale;

            SetField(circuit, "lastPingMics", Mics.FastSystem - Mics.FromMinutes(2));
            await circuit.Maintain(TestContext.Current.CancellationToken);

            // The terminal maintains and cleans its circuits too, so the ping may have been sent by its own task.
            var stopwatch = Stopwatch.StartNew();
            while (true)
            {
                circuit.Clean();
                if ((server.LastEventMics > stale && connection.LastEventMics > stale) || stopwatch.Elapsed > TimeSpan.FromSeconds(5))
                {
                    break;
                }

                await Task.Delay(20, TestContext.Current.CancellationToken);
            }

            Assert.True(server.LastEventMics > stale, "The relay did not refresh its control connection.");
            Assert.True(connection.LastEventMics > stale, "The owner of the circuit did not refresh its control connection.");
            Assert.Equal(1, circuit.NumberOfRelays);
        }
        finally
        {
            await circuit.Close();
        }
    }

    #endregion

    #region Endpoint cache

    [Fact]
    public void RestrictedEndpointsDoNotEvictGrantedOnes()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var agent = new RelayAgent(terminal.RelayControl, terminal);
        try
        {
            var destination = new NetAddress(IPAddress.Loopback, 23000);
            Assert.True(agent.GetEndPoint_NotThreadSafe(destination, RelayAgent.EndpointOperation.SetUnrestricted).Unrestricted);

            // Replies to unknown senders (Update) and the addresses of packets received through the own circuits (None).
            for (var i = 0; i < 150; i++)
            {
                var operation = (i & 1) == 0 ? RelayAgent.EndpointOperation.Update : RelayAgent.EndpointOperation.None;
                var result = agent.GetEndPoint_NotThreadSafe(new NetAddress(IPAddress.Loopback, (ushort)(24000 + i)), operation);
                Assert.NotNull(result.EndPoint);
                Assert.False(result.Unrestricted);
            }

            Assert.True(agent.GetEndPoint_NotThreadSafe(destination, RelayAgent.EndpointOperation.Lookup).Unrestricted);
            Assert.Equal(100, CountEndpoints(agent));

            // Grants replace the restricted endpoints first, and then the grant that was not used for the longest time.
            var granted = Enumerable.Range(0, 100).Select(i => new NetAddress(IPAddress.Loopback, (ushort)(25000 + i))).ToArray();
            foreach (var x in granted)
            {
                Assert.True(agent.GetEndPoint_NotThreadSafe(x, RelayAgent.EndpointOperation.SetUnrestricted).Unrestricted);
            }

            Assert.Equal(100, CountEndpoints(agent));
            Assert.Null(agent.GetEndPoint_NotThreadSafe(destination, RelayAgent.EndpointOperation.Lookup).EndPoint);

            // A cache full of grants: restricted endpoints are resolved, but not stored.
            foreach (var operation in new[] { RelayAgent.EndpointOperation.None, RelayAgent.EndpointOperation.Update, RelayAgent.EndpointOperation.SetRestricted, })
            {
                var address = new NetAddress(IPAddress.Loopback, (ushort)(26000 + (int)operation));
                var result = agent.GetEndPoint_NotThreadSafe(address, operation);
                Assert.Equal(26000 + (int)operation, result.EndPoint!.Port);
                Assert.False(result.Unrestricted);
                Assert.Null(agent.GetEndPoint_NotThreadSafe(address, RelayAgent.EndpointOperation.Lookup).EndPoint);
            }

            Assert.Equal(100, CountEndpoints(agent));
            Assert.All(granted, x => Assert.True(agent.GetEndPoint_NotThreadSafe(x, RelayAgent.EndpointOperation.Lookup).Unrestricted));

            var another = new NetAddress(IPAddress.Loopback, 27000);
            Assert.True(agent.GetEndPoint_NotThreadSafe(another, RelayAgent.EndpointOperation.SetUnrestricted).Unrestricted);
            Assert.Equal(100, CountEndpoints(agent));
            Assert.Null(agent.GetEndPoint_NotThreadSafe(granted[0], RelayAgent.EndpointOperation.Lookup).EndPoint);
            Assert.True(agent.GetEndPoint_NotThreadSafe(granted[1], RelayAgent.EndpointOperation.Lookup).Unrestricted);
            Assert.True(agent.GetEndPoint_NotThreadSafe(another, RelayAgent.EndpointOperation.Lookup).Unrestricted);
        }
        finally
        {
            agent.Stop();
        }
    }

    [Theory]
    [InlineData(PacketType.Connect, true)]
    [InlineData(PacketType.Protected, true)]
    [InlineData(PacketType.Ping, false)]
    [InlineData(PacketType.ConnectResponse, false)]
    [InlineData(PacketType.PingResponse, false)]
    [InlineData(PacketType.ProtectedResponse, false)]
    public void OnlyPacketsOfAClientOpenThePathForReplies(PacketType packetType, bool opened)
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        using var client = this.CreateClient();
        using var server = this.CreateServer();
        var agent = new RelayAgent(terminal.RelayControl, terminal);
        try
        {
            var block = new AssignRelayBlock(false, false);
            Assert.Equal(RelayResult.Success, agent.AddExchange(server, block, out var inner, out var outer, 10));
            var key = CreateKey(block, inner, outer, client);

            // A grant that has expired, as after a minute without a packet to the destination.
            var expired = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 34567));
            agent.GetEndPoint_NotThreadSafe(new(expired), RelayAgent.EndpointOperation.SetUnrestricted);
            agent.GetEndPoint_NotThreadSafe(new(expired), RelayAgent.EndpointOperation.SetRestricted);
            Assert.False(agent.GetEndPoint_NotThreadSafe(new(expired), RelayAgent.EndpointOperation.Lookup).Unrestricted);

            // A destination that the relay does not know, as after its grant was removed from the cache.
            var unknown = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 34568));

            var forwarded = 0;
            foreach (var destination in new[] { expired, unknown, })
            {
                // The relay forwards the packet of its owner in any case.
                var packet = Encrypt(key, new(destination), packetType);
                Assert.False(agent.ProcessRelay(server.DestinationEndpoint, inner, packet, out _));
                packet.Return();
                Assert.Equal(++forwarded, GetQueue(agent).Count);
                Assert.Equal(opened, agent.GetEndPoint_NotThreadSafe(new(destination), RelayAgent.EndpointOperation.Lookup).Unrestricted);

                // The reply of the destination reaches the owner only through an open path.
                Assert.False(SendFromOutside(agent, destination, outer, PacketType.ProtectedResponse));
                forwarded += opened ? 1 : 0;
                Assert.Equal(forwarded, GetQueue(agent).Count);
            }
        }
        finally
        {
            agent.Stop();
        }
    }

    [Fact]
    public async Task ARelayedConnectionReceivesRepliesAgainAfterItsGrantHasExpired()
    {// Client (NetTerminal) -> Relay (Alternative) -> Server (Alternative)
        var terminal = this.fixture.NetUnit.NetTerminal;
        var seedKey = SeedKey.NewSignature();
        Assert.IsType<CertificateRelayControl>(terminal.RelayControl).SetCertificatePublicKey(seedKey.GetSignaturePublicKey());
        var circuit = terminal.OutgoingCircuit;
        var agent = this.fixture.NetUnit.Alternative!.RelayAgent;
        try
        {
            using (var relayConnection = await terminal.ConnectForRelay(Alternative.NetNode, false, 0))
            {
                Assert.NotNull(relayConnection);
                var block = circuit.NewAssignRelayBlock();
                var token = new CertificateToken<AssignRelayBlock>(block);
                relayConnection.SignWithSalt(token, seedKey);
                var assignment = await relayConnection.SendAndReceive<CertificateToken<AssignRelayBlock>, AssignRelayResponse>(token, 0, TestContext.Current.CancellationToken);
                Assert.Equal(NetResult.Success, assignment.Result);
                Assert.Equal(RelayResult.Success, await circuit.AddRelay(block, assignment.Value!, relayConnection));
            }

            using var connection = await terminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse, 1);
            Assert.NotNull(connection);
            var destination = new NetAddress(connection.DestinationEndpoint);
            var service = connection.GetService<IBasicService>();
            Assert.Equal(43, await service.IncrementInt(42).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.True(agent.GetEndPoint_NotThreadSafe(destination, RelayAgent.EndpointOperation.Lookup).Unrestricted);

            // The connection stays open, but is silent for longer than the grant lasts (a minute).
            await Task.Delay(100, TestContext.Current.CancellationToken);
            agent.GetEndPoint_NotThreadSafe(destination, RelayAgent.EndpointOperation.SetRestricted);

            // The next request opens the path for its response. The connection was not usable anymore without a new handshake.
            Assert.Equal(2, await service.IncrementInt(1).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.True(agent.GetEndPoint_NotThreadSafe(destination, RelayAgent.EndpointOperation.Lookup).Unrestricted);
        }
        finally
        {
            await circuit.Close();
        }
    }

    [Fact]
    public void TheOwnAddressOfARelayIsResolvedWithoutTheLoopbackAlias()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var stats = terminal.NetStats;
        var ownNode = typeof(NetStats).GetProperty(nameof(NetStats.OwnNetNode))!;
        var previous = stats.OwnNetNode;
        var own = new NetAddress(IPAddress.Parse("8.8.8.8"), 50000);
        stats.SetOwnNetNodeForTest(own, Alternative.PublicKey);
        var agent = new RelayAgent(terminal.RelayControl, terminal);
        try
        {
            // A direct connection to the own address uses the loopback address.
            var address = own;
            Assert.True(stats.TryCreateEndpoint(ref address, EndpointResolution.PreferIpv6, out var direct));
            Assert.True(IPAddress.IsLoopback(direct.EndPoint!.Address));

            // The relay forwards to the address that the owner of the exchange named, which is also the address in its connection.
            var forwarded = agent.GetEndPoint_NotThreadSafe(own, RelayAgent.EndpointOperation.SetUnrestricted);
            Assert.Equal(new IPEndPoint(IPAddress.Parse("8.8.8.8"), 50000), forwarded.EndPoint);

            // The reply comes from the address to which the packet was sent, and must be found as granted.
            var reply = new NetAddress(new NetEndpoint(0, forwarded.EndPoint));
            Assert.True(agent.GetEndPoint_NotThreadSafe(reply, RelayAgent.EndpointOperation.Lookup).Unrestricted);
        }
        finally
        {
            agent.Stop();
            ownNode.SetValue(stats, previous);
        }
    }

    #endregion

    #region Unknown senders

    [Fact]
    public void OpenSesamiPacketsAreLimitedByTheRestrictedInterval()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        using var server = this.CreateServer();
        var agent = new RelayAgent(new TestRelayControl(Mics.FromSeconds(30)), terminal);
        var queue = GetQueue(agent);
        try
        {
            Assert.Equal(RelayResult.Success, agent.AddExchange(server, new(true, false), out var inner, out var outer, 10));
            var exchange = GetExchange(agent, inner);
            var remote = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 23456));

            // One packet in the interval.
            exchange.LastRestrictedMics = Mics.FastSystem - Mics.FromMinutes(1);
            Assert.False(SendFromOutside(agent, remote, outer, PacketType.OpenSesami));
            Assert.Single(queue);
            Assert.False(SendFromOutside(agent, remote, outer, PacketType.OpenSesami));
            Assert.False(SendFromOutside(agent, new(0, new IPEndPoint(IPAddress.Loopback, 23457)), outer, PacketType.OpenSesami));
            Assert.Single(queue);
            Assert.Equal(9, agent.ProcessPingRelay(inner)!.RelayPoint);

            // The next interval.
            exchange.LastRestrictedMics = Mics.FastSystem - Mics.FromMinutes(1);
            Assert.False(SendFromOutside(agent, remote, outer, PacketType.OpenSesami));
            Assert.Equal(2, queue.Count);
            Assert.Equal(8, agent.ProcessPingRelay(inner)!.RelayPoint);

            // Other packets of unknown nodes are not allowed for this exchange.
            exchange.LastRestrictedMics = Mics.FastSystem - Mics.FromMinutes(1);
            Assert.False(SendFromOutside(agent, remote, outer, PacketType.Ping));
            Assert.Equal(2, queue.Count);
        }
        finally
        {
            agent.Stop();
        }
    }

    [Theory]
    [InlineData(PacketType.OpenSesami)]
    [InlineData(PacketType.Ping)]
    public void PacketsOfUnknownNodesAreDiscardedWithoutARestrictedInterval(PacketType packetType)
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        using var server = this.CreateServer();
        var agent = new RelayAgent(new TestRelayControl(0), terminal);
        try
        {
            Assert.Equal(RelayResult.Success, agent.AddExchange(server, new(true, true), out var inner, out var outer, 10));
            var remote = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 23456));
            Assert.False(SendFromOutside(agent, remote, outer, packetType));
            Assert.Empty(GetQueue(agent));
            Assert.Equal(10, agent.ProcessPingRelay(inner)!.RelayPoint);

            // A node to which the owner has sent a packet is not limited.
            agent.GetEndPoint_NotThreadSafe(new(remote), RelayAgent.EndpointOperation.SetUnrestricted);
            Assert.False(SendFromOutside(agent, remote, outer, packetType));
            Assert.Single(GetQueue(agent));
        }
        finally
        {
            agent.Stop();
        }
    }

    #endregion

    #region End of an exchange

    [Fact]
    public void AnExhaustedExchangeIsReleasedAndItsControlConnectionClosed()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var connections = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, terminal);
        using var client = this.CreateClient();
        using var server = this.CreateServer(connections);
        GetField<ServerConnection.GoshujinClass>(connections, "serverConnections").Add(server);
        var agent = new RelayAgent(terminal.RelayControl, terminal);
        try
        {
            var block = new AssignRelayBlock(false, false);
            Assert.Equal(RelayResult.Success, agent.AddExchange(server, block, out var inner, out var outer, 1));
            Assert.Equal(inner, server.InnerRelayId);
            var key = CreateKey(block, inner, outer, client);

            // The last point.
            Assert.True(Relay());
            Assert.Equal(0, agent.ProcessPingRelay(inner)!.RelayPoint);
            Assert.Equal(1, agent.NumberOfExchanges);
            Assert.True(server.IsOpen);

            Assert.False(Relay());
            Assert.Equal(0, agent.NumberOfExchanges);
            Assert.Null(agent.ProcessPingRelay(inner));
            Assert.Null(agent.ProcessPingRelay(outer));
            Assert.Equal(string.Empty, agent.ToString());
            Assert.Equal(0, server.InnerRelayId);
            Assert.True(server.IsClosed);
            Assert.False(Relay());

            // The connection does not keep the id of the released exchange, so it can get another one.
            Assert.Equal(RelayResult.Success, agent.AddExchange(server, block, out var inner2, out _, 1));
            Assert.Equal(inner2, server.InnerRelayId);
            Assert.Equal(1, agent.NumberOfExchanges);

            bool Relay()
            {
                var packet = Encrypt(key, NetAddress.Relay);
                try
                {
                    return agent.ProcessRelay(server.DestinationEndpoint, inner, packet, out _);
                }
                finally
                {
                    packet.Return();
                }
            }
        }
        finally
        {
            agent.Stop();
            connections.CloseInternal(server, false);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnExchangeWithoutPointsStopsForwardingAndIsReleased(bool toOuterRelay)
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        using var client = this.CreateClient();
        using var next = this.CreateClient(port: 12346, embryo: 0x5a); // The connection to the next relay has other keys.
        using var server = this.CreateServer();
        var agent = new RelayAgent(terminal.RelayControl, terminal);
        var queue = GetQueue(agent);
        try
        {
            var block = new AssignRelayBlock(false, false);
            var block2 = new AssignRelayBlock(false, false);
            Assert.Equal(RelayResult.Success, agent.AddExchange(server, block, out var inner, out var outer, 1));
            var remote = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 23456));
            var outerRelay = new NetEndpoint(9, new IPEndPoint(IPAddress.Loopback, 45678));
            RelayKey? key = null;
            if (toOuterRelay)
            {// The circuit has a second relay, so this relay cannot decrypt the header and passes the packet on.
                var exchange = GetExchange(agent, inner);
                exchange.OuterEndpoint = outerRelay;
                exchange.OuterKeyAndNonce = block2.InnerKeyAndNonce.ToArray();
                var nodes = new RelayNode.GoshujinClass();
                nodes.Add(new(block, new(RelayResult.Success, inner, outer, 10, 1000, null), client));
                nodes.Add(new(block2, new(RelayResult.Success, 9, 10, 10, 1000, null), next));
                key = new(nodes);
            }
            else
            {
                agent.GetEndPoint_NotThreadSafe(new(remote), RelayAgent.EndpointOperation.SetUnrestricted);
            }

            // The last point.
            Assert.False(Forward());
            Assert.True(queue.TryPeek(out var item));
            Assert.Equal(toOuterRelay ? outerRelay.EndPoint : server.DestinationEndpoint.EndPoint, item.EndPoint);
            Assert.Equal(toOuterRelay ? outer : inner, BitConverter.ToUInt16(item.MemoryOwner.Span)); // SourceRelayId
            Assert.Equal(toOuterRelay ? (ushort)9 : (ushort)0, BitConverter.ToUInt16(item.MemoryOwner.Span.Slice(sizeof(ushort)))); // DestinationRelayId
            Assert.Equal(0, agent.ProcessPingRelay(inner)!.RelayPoint);
            Assert.Equal(1, agent.NumberOfExchanges);

            Assert.False(Forward());
            Assert.Single(queue);
            Assert.Equal(0, agent.NumberOfExchanges);
            Assert.Null(agent.ProcessPingRelay(inner));
            Assert.Null(agent.ProcessPingRelay(outer));
            Assert.Equal(0, server.InnerRelayId);

            // The relay ids do not belong to an exchange anymore.
            Assert.False(Forward());
            Assert.Single(queue);

            bool Forward()
            {
                if (key is null)
                {// Another node -> this relay -> the owner of the exchange.
                    return SendFromOutside(agent, remote, outer);
                }

                // The owner of the exchange -> this relay -> the next relay.
                var packet = Encrypt(key, new NetAddress(IPAddress.Loopback, 34567));
                try
                {
                    return agent.ProcessRelay(server.DestinationEndpoint, inner, packet, out _);
                }
                finally
                {
                    packet.Return();
                }
            }
        }
        finally
        {
            agent.Stop();
        }
    }

    [Fact]
    public void CleanRemovesTheExchangesOfClosedControlConnections()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var connections = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, terminal);
        using var server = this.CreateServer(connections);
        using var other = this.CreateServer(connections, 12346);
        var servers = GetField<ServerConnection.GoshujinClass>(connections, "serverConnections");
        servers.Add(server);
        servers.Add(other);
        var agent = new RelayAgent(terminal.RelayControl, terminal);
        try
        {
            Assert.Equal(RelayResult.Success, agent.AddExchange(server, new(false, false), out var inner, out var outer, 10));
            Assert.Equal(RelayResult.Success, agent.AddExchange(other, new(false, false), out var inner2, out _, 10));

            // Exchanges in use.
            AllowClean(agent);
            agent.Clean();
            Assert.Equal(2, agent.NumberOfExchanges);

            // The owner closed the connection, or it was closed after its retention.
            connections.CloseInternal(server, false);
            Assert.True(server.IsClosed);
            AllowClean(agent);
            agent.Clean();
            Assert.Equal(1, agent.NumberOfExchanges);
            Assert.Null(agent.ProcessPingRelay(inner));
            Assert.Null(agent.ProcessPingRelay(outer));
            Assert.Equal(0, server.InnerRelayId);
            Assert.NotNull(agent.ProcessPingRelay(inner2));
            Assert.Equal(inner2, other.InnerRelayId);
            Assert.True(other.IsOpen);
        }
        finally
        {
            agent.Stop();
            connections.CloseInternal(other, false);
        }
    }

    [Fact]
    public void CleanRemovesExchangesThatWereNotUsedForTheRetention()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var connections = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, terminal);
        using var client = this.CreateClient();
        using var server = this.CreateServer(connections);
        GetField<ServerConnection.GoshujinClass>(connections, "serverConnections").Add(server);
        var agent = new RelayAgent(terminal.RelayControl, terminal);
        try
        {
            var block = new AssignRelayBlock(false, false);
            var retention = terminal.RelayControl.DefaultRelayRetensionMics;
            var lastAccess = typeof(RelayExchange).GetProperty(nameof(RelayExchange.LastAccessMics))!;
            Assert.Equal(RelayResult.Success, agent.AddExchange(server, block, out var inner, out var outer, 10));
            var exchange = GetExchange(agent, inner);
            Assert.Equal(retention, exchange.RelayRetensionMics);

            // Within the retention.
            lastAccess.SetValue(exchange, Mics.FastSystem - retention + Mics.FromMinutes(1));
            AllowClean(agent);
            agent.Clean();
            Assert.Equal(1, agent.NumberOfExchanges);
            Assert.True(server.IsOpen);

            // A relayed packet starts the retention again.
            var stale = Mics.FastSystem - retention - Mics.FromSeconds(1);
            lastAccess.SetValue(exchange, stale);
            var packet = Encrypt(CreateKey(block, inner, outer, client), NetAddress.Relay);
            Assert.True(agent.ProcessRelay(server.DestinationEndpoint, inner, packet, out _));
            packet.Return();
            Assert.True(exchange.LastAccessMics > stale);
            AllowClean(agent);
            agent.Clean();
            Assert.Equal(1, agent.NumberOfExchanges);

            // No packet during the retention: the exchange is released and its control connection is closed.
            lastAccess.SetValue(exchange, stale);
            AllowClean(agent);
            agent.Clean();
            Assert.Equal(0, agent.NumberOfExchanges);
            Assert.Null(agent.ProcessPingRelay(inner));
            Assert.Equal(0, server.InnerRelayId);
            Assert.True(server.IsClosed);
        }
        finally
        {
            agent.Stop();
            connections.CloseInternal(server, false);
        }
    }

    [Fact]
    public void CleanRunsOnceInItsInterval()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        using var server = this.CreateServer();
        var agent = new RelayAgent(terminal.RelayControl, terminal);
        try
        {
            AllowClean(agent);
            agent.Clean();

            // An exchange to remove, but the last cleanup was a moment ago.
            server.ChangeStateInternal(Connection.State.Closed);
            Assert.Equal(RelayResult.Success, agent.AddExchange(server, new(false, false), out var inner, out _, 10));
            agent.Clean();
            Assert.Equal(1, agent.NumberOfExchanges);

            AllowClean(agent);
            agent.Clean();
            Assert.Equal(0, agent.NumberOfExchanges);
            Assert.Null(agent.ProcessPingRelay(inner));
        }
        finally
        {
            agent.Stop();
        }
    }

    #endregion

    private static T GetField<T>(object instance, string name)
        => (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

    private static void SetField(object instance, string name, object value)
        => instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, value);

    private static ConcurrentQueue<NetSender.Item> GetQueue(RelayAgent agent)
        => GetField<ConcurrentQueue<NetSender.Item>>(agent, "sendItems");

    private static int CountEndpoints(RelayAgent agent)
        => GetField<IEnumerable>(agent, "endPointCache").Cast<object>().Count();

    private static RelayExchange GetExchange(RelayAgent agent, ushort relayId)
    {
        var items = GetField<RelayExchange.GoshujinClass>(agent, "items");
        using (items.LockObject.EnterScope())
        {
            return items.RelayIdChain.FindFirst(relayId)!;
        }
    }

    private static void AllowClean(RelayAgent agent)
        => SetField(agent, "lastCleanMics", Mics.FastSystem - Mics.FromMinutes(1)); // RelayAgent.Clean() does nothing for ten seconds after it ran.

    private static RelayKey CreateKey(AssignRelayBlock block, ushort inner, ushort outer, ClientConnection client)
    {
        var nodes = new RelayNode.GoshujinClass();
        nodes.Add(new(block, new(RelayResult.Success, inner, outer, 10, 1000, null), client));
        return new(nodes);
    }

    private static BytePool.RentedMemory Encrypt(RelayKey key, NetAddress destination, PacketType packetType = PacketType.Ping)
    {// A packet of the owner of the circuit, to the relay itself or through all relays to the destination.
        PacketTerminal.CreatePacket(1, new PingPacket("inside"), out var content);
        BitConverter.TryWriteBytes(content.Span.Slice(PacketTypeOffset), (ushort)packetType);
        try
        {
            Assert.True(key.TryEncrypt(destination == NetAddress.Relay ? -1 : 1, destination, content.Span, out var encrypted, out _));
            return encrypted;
        }
        finally
        {
            content.Return();
        }
    }

    private static bool SendFromOutside(RelayAgent agent, NetEndpoint source, ushort outerRelayId, PacketType packetType = PacketType.Ping)
    {// A packet of another node to the outer relay id.
        PacketTerminal.CreatePacket(1, new PingPacket("outside"), out var packet);
        BitConverter.TryWriteBytes(packet.Span.Slice(sizeof(ushort)), outerRelayId);
        BitConverter.TryWriteBytes(packet.Span.Slice(PacketTypeOffset), (ushort)packetType);
        try
        {
            return agent.ProcessRelay(source, outerRelayId, packet, out _);
        }
        finally
        {
            packet.Return();
        }
    }

    private static byte[] CreateEmbryo(byte value)
    {
        var embryo = new byte[Connection.EmbryoSize];
        embryo.AsSpan().Fill(value);
        return embryo;
    }

    private ClientConnection CreateClient(ConnectionTerminal? connections = null, ushort port = InnerPort, byte embryo = 0)
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var connection = new ClientConnection(terminal.PacketTerminal, connections ?? terminal.ConnectionTerminal, port, Alternative.NetNode, new(0, new IPEndPoint(IPAddress.Loopback, port)));
        connection.Initialize(new ConnectionAgreement(), CreateEmbryo(embryo));
        return connection;
    }

    private ServerConnection CreateServer(ConnectionTerminal? connections = null, ushort port = InnerPort, byte embryo = 0)
    {// The other side of CreateClient(). It is a separate object and not a bidirectional pair, which would share the time of the last event.
        var terminal = this.fixture.NetUnit.NetTerminal;
        var connection = new ServerConnection(terminal.PacketTerminal, connections ?? terminal.ConnectionTerminal, port, Alternative.NetNode, new(0, new IPEndPoint(IPAddress.Loopback, port)));
        connection.Initialize(new ConnectionAgreement(), CreateEmbryo(embryo));
        return connection;
    }

    private sealed class TestRelayControl(long restrictedIntervalMics) : IRelayControl
    {
        public int MaxRelayExchanges => 10;

        public long DefaultRelayRetensionMics => Mics.FromMinutes(5);

        public long DefaultMaxRelayPoint => 100;

        public long DefaultRestrictedIntervalMics => restrictedIntervalMics;
    }
}
