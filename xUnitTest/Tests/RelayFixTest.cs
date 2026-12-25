// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections;
using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using Arc.Collections;
using Netsphere;
using Netsphere.Core;
using Netsphere.Crypto;
using Netsphere.Packet;
using Netsphere.Relay;
using Xunit;

namespace xUnitTest.NetsphereTest;

[Collection(NetFixtureCollection.Name)]
public class RelayFixTest
{
    private const int PacketTypeOffset = 8; // Relay ids (4) and checksum (4).
    private const int SaltOffset = RelayHeader.RelayIdLength; // The salt follows the relay ids, and is not encrypted.
    private const ushort InnerPort = 12345; // The node that owns the relay, and the relay as seen from it.
    private const ushort FillerPort = 12399; // The owner of the exchange that fills the send queue.

    private readonly NetFixture fixture;

    public RelayFixTest(NetFixture fixture) => this.fixture = fixture;

    #region Growing circuit

    [Fact]
    public async Task AddingARelayClosesTheConnectionsThatUseTheCircuit()
    {// Client (NetTerminal) -> Relay (Alternative) [-> Relay (Alternative)] -> Server (Alternative)
        var terminal = this.fixture.NetUnit.NetTerminal;
        var seedKey = SeedKey.NewSignature();
        Assert.IsType<CertificateRelayControl>(terminal.RelayControl).SetCertificatePublicKey(seedKey.GetSignaturePublicKey());
        var circuit = terminal.OutgoingCircuit;
        try
        {
            await this.AddRelay(circuit, seedKey);
            using var connection = await terminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse, 1);
            Assert.NotNull(connection);
            Assert.Equal(43, await connection.GetService<IBasicService>().IncrementInt(42).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

            // The server knows the connection by the address of the first relay, which forwards only to the second relay from now on.
            await this.AddRelay(circuit, seedKey);
            Assert.Equal(2, circuit.NumberOfRelays);
            Assert.False(connection.IsOpen, "A connection through the previous exit of the circuit stayed open.");

            // The application connects again, instead of waiting for the timeouts of a connection that cannot be answered.
            using var connection2 = await terminal.Connect(Alternative.NetNode, Connection.ConnectMode.ReuseIfAvailable, 1);
            Assert.NotNull(connection2);
            Assert.NotSame(connection, connection2);
            Assert.Equal(2, await connection2.GetService<IBasicService>().IncrementInt(1).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

            // The connections to the relays themselves stay open: a circuit with a closed one would be removed.
            circuit.Clean();
            Assert.Equal(2, circuit.NumberOfRelays);
        }
        finally
        {
            await circuit.Close();
        }
    }

    [Fact]
    public async Task ANodeCanProvideSeveralRelaysOfACircuit()
    {// The endpoint of a relay in a circuit has the relay id that its node assigned, so the endpoint of the node itself is never a duplicate of it.
        var terminal = this.fixture.NetUnit.NetTerminal;
        using var client = this.CreateClient();
        var circuit = new RelayCircuit(terminal, false);
        try
        {
            var endpoint = client.DestinationEndpoint;
            Assert.Equal(RelayResult.Success, circuit.CanAddRelay(1, endpoint));
            Assert.Equal(RelayResult.Success, await circuit.AddRelay(circuit.NewAssignRelayBlock(), new(RelayResult.Success, 1, 2, 10, Mics.FromMinutes(5), null), client));

            // RelayTest.TestOutgoing() builds such a circuit: both of its relays are the alternative terminal.
            Assert.Equal(RelayResult.Success, circuit.CanAddRelay(3, endpoint));
            Assert.Equal(RelayResult.DuplicateRelayId, circuit.CanAddRelay(1, endpoint));
            Assert.Equal(RelayResult.InvalidEndpoint, circuit.CanAddRelay(3, new NetEndpoint(1, endpoint.EndPoint)));
        }
        finally
        {
            await circuit.Close();
        }
    }

    #endregion

    #region Send queue

    [Fact]
    public void DatagramsOfTheOwnerAreDroppedWhenTheSenderDoesNotKeepUp()
    {// The owner of an exchange -> this relay -> another node.
        const int Excess = 100;
        const int Points = RelayAgent.MaxSendItems + 1_000;
        var terminal = this.fixture.NetUnit.NetTerminal;
        var agent = new RelayAgent(new TestRelayControl(), terminal);
        var queue = GetQueue(agent);
        using var owner = this.CreateOwner(agent, InnerPort, Points);
        BytePool.RentedMemory first = default;
        try
        {
            // Nothing takes the datagrams out of the queue, as when the own packets of the node use the whole capacity of the sender.
            var destination = new NetAddress(IPAddress.Loopback, 34567);
            for (var i = 0; i < RelayAgent.MaxSendItems + Excess; i++)
            {
                var packet = Encrypt(owner.Key, destination, PacketType.Connect);
                Assert.False(agent.ProcessRelay(owner.Endpoint, owner.Inner, packet, out _));

                // The queue shares the buffer of a datagram that it holds. This test still has its own reference.
                Assert.Equal(i < RelayAgent.MaxSendItems ? 2 : 1, packet.Owner!.ReferenceCount);
                if (i == 0)
                {
                    first = packet;
                }
                else
                {
                    packet.Return();
                }
            }

            Assert.Equal(RelayAgent.MaxSendItems, queue.Count);
            Assert.Equal(Points - RelayAgent.MaxSendItems, owner.RelayPoint); // A dropped datagram costs no relay point.

            // A dropped datagram opens no path for replies either: the node to which it was addressed does not know of it.
            var other = new NetAddress(IPAddress.Loopback, 34568);
            owner.Send(other, PacketType.Connect);
            Assert.Null(agent.GetEndPoint_NotThreadSafe(other, RelayAgent.EndpointOperation.Lookup).EndPoint);
            Assert.Equal(RelayAgent.MaxSendItems, queue.Count);

            // The sender takes a datagram, and the relay forwards one again.
            Assert.True(queue.TryDequeue(out var item));
            Assert.Same(first.Owner, item.MemoryOwner.Owner); // First in, first out.
            item.MemoryOwner.Return();
            owner.Send(other, PacketType.Connect);
            Assert.True(agent.GetEndPoint_NotThreadSafe(other, RelayAgent.EndpointOperation.Lookup).Unrestricted);
            Assert.Equal(RelayAgent.MaxSendItems, queue.Count);
            Assert.Equal(Points - RelayAgent.MaxSendItems - 1, owner.RelayPoint);

            // A relay that stops gives the buffers back.
            Assert.True(queue.TryPeek(out item));
            var second = item.MemoryOwner.IncrementAndShare();
            Assert.Equal(2, second.Owner!.ReferenceCount);
            agent.Stop();
            Assert.Empty(queue);
            Assert.Equal(1, second.Owner.ReferenceCount);
            second.Return();
        }
        finally
        {
            first.Return();
            agent.Stop();
        }
    }

    [Fact]
    public void DatagramsForTheNextRelayAreDroppedWhenTheSenderDoesNotKeepUp()
    {// The owner of an exchange -> this relay -> the next relay of the circuit.
        var terminal = this.fixture.NetUnit.NetTerminal;
        using var client = this.CreateClient();
        using var next = this.CreateClient(port: 12346, embryo: 0x5a); // The connection to the next relay has other keys.
        using var server = this.CreateServer();
        var agent = new RelayAgent(new TestRelayControl(), terminal);
        var queue = GetQueue(agent);
        try
        {
            // The circuit has a second relay, so this relay cannot decrypt the header and passes the packet on.
            var block = new AssignRelayBlock(false, false);
            var block2 = new AssignRelayBlock(false, false);
            Assert.Equal(RelayResult.Success, agent.AddExchange(server, block, out var inner, out var outer, 10));
            var nextRelay = new NetEndpoint(9, new IPEndPoint(IPAddress.Loopback, 45678));
            var exchange = GetExchange(agent, inner);
            exchange.OuterEndpoint = nextRelay;
            exchange.OuterKeyAndNonce = block2.InnerKeyAndNonce.ToArray();
            var nodes = new RelayNode.GoshujinClass();
            nodes.Add(new(block, new(RelayResult.Success, inner, outer, 10, 1000, null), client));
            nodes.Add(new(block2, new(RelayResult.Success, 9, 10, 10, 1000, null), next));
            var key = new RelayKey(nodes);

            this.FillSendQueue(agent);
            Forward();
            Assert.Equal(RelayAgent.MaxSendItems, queue.Count);
            Assert.Equal(10, exchange.RelayPoint); // A dropped datagram costs no relay point.

            // The sender takes a datagram, and the relay forwards one again.
            Assert.True(queue.TryDequeue(out var item));
            item.MemoryOwner.Return();
            Forward();
            Assert.Equal(RelayAgent.MaxSendItems, queue.Count);
            Assert.Equal(9, exchange.RelayPoint);
            Assert.Equal(nextRelay.EndPoint, queue.Last().EndPoint);

            void Forward()
            {
                var packet = Encrypt(key, new NetAddress(IPAddress.Loopback, 34567));
                try
                {
                    Assert.False(agent.ProcessRelay(server.DestinationEndpoint, inner, packet, out _));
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
    public void DatagramsOfOtherNodesAreDroppedWhenTheSenderDoesNotKeepUp()
    {// Another node -> this relay -> the owner of an exchange.
        var terminal = this.fixture.NetUnit.NetTerminal;
        var agent = new RelayAgent(new TestRelayControl(), terminal);
        var queue = GetQueue(agent);
        using var owner = this.CreateOwner(agent, InnerPort, 10, allowUnknownIncoming: true);
        try
        {
            var known = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 23456));
            var unknown = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 23457));
            owner.Send(new(known), PacketType.Connect);
            Assert.True(queue.TryDequeue(out var item));
            item.MemoryOwner.Return();
            Assert.Equal(9, owner.RelayPoint);
            this.FillSendQueue(agent);

            // A node to which the owner has sent a packet.
            owner.Receive(known);
            Assert.Equal(RelayAgent.MaxSendItems, queue.Count);
            Assert.Equal(9, owner.RelayPoint); // A dropped datagram costs no relay point.

            // An unknown node may send one packet in the restricted interval. A packet that is dropped does not use the interval up.
            var lastRestricted = Mics.FastSystem - Mics.FromMinutes(1);
            owner.Exchange.LastRestrictedMics = lastRestricted;
            owner.Receive(unknown);
            Assert.Equal(RelayAgent.MaxSendItems, queue.Count);
            Assert.Equal(lastRestricted, owner.Exchange.LastRestrictedMics);
            Assert.Equal(9, owner.RelayPoint);

            // The sender takes a datagram, and the relay forwards the packet of the unknown node when it comes again.
            Assert.True(queue.TryDequeue(out item));
            item.MemoryOwner.Return();
            owner.Receive(unknown);
            Assert.Equal(RelayAgent.MaxSendItems, queue.Count);
            Assert.True(owner.Exchange.LastRestrictedMics > lastRestricted);
            Assert.Equal(8, owner.RelayPoint);
            Assert.Equal(owner.Endpoint.EndPoint, queue.Last().EndPoint);
        }
        finally
        {
            agent.Stop();
        }
    }

    #endregion

    #region Grants

    [Fact]
    public void AGrantCountsOnlyForTheExchangeWhoseOwnerMadeIt()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var agent = new RelayAgent(new TestRelayControl(), terminal);
        var queue = GetQueue(agent);
        using var a = this.CreateOwner(agent, InnerPort, 10);
        using var b = this.CreateOwner(agent, 12346, 10);
        try
        {
            // The owner of A connects to a node, which answers.
            var node = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 34567));
            a.Send(new(node), PacketType.Connect);
            Assert.Single(queue);
            a.Receive(node, PacketType.ConnectResponse);
            Assert.Equal(2, queue.Count);
            Assert.Equal(8, a.RelayPoint);

            // For B it is an unknown node, and B does not accept unknown nodes. Its packets cost the owner of B nothing.
            b.Receive(node);
            b.Receive(node, PacketType.ConnectResponse);
            Assert.Equal(2, queue.Count);
            Assert.Equal(10, b.RelayPoint);

            // The owner of B sends a packet that only a server sends. The relay forwards it, but it opens no path, also not the one that A has opened.
            b.Send(new(node), PacketType.ProtectedResponse);
            Assert.Equal(3, queue.Count);
            b.Receive(node);
            Assert.Equal(3, queue.Count);
            Assert.Equal(9, b.RelayPoint);

            // The owner of B connects to the node as well.
            b.Send(new(node), PacketType.Connect);
            b.Receive(node, PacketType.ConnectResponse);
            Assert.Equal(5, queue.Count);
            Assert.Equal(7, b.RelayPoint);

            // A grant without an exchange is valid for all of them. Only this test makes such grants.
            var forAll = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 34568));
            agent.GetEndPoint_NotThreadSafe(new(forAll), RelayAgent.EndpointOperation.SetUnrestricted);
            a.Receive(forAll);
            b.Receive(forAll);
            Assert.Equal(7, queue.Count);

            // Restricting a node takes the grants of all exchanges away.
            agent.GetEndPoint_NotThreadSafe(new(forAll), RelayAgent.EndpointOperation.SetRestricted);
            agent.GetEndPoint_NotThreadSafe(new(node), RelayAgent.EndpointOperation.SetRestricted);
            a.Receive(forAll);
            b.Receive(forAll);
            a.Receive(node);
            b.Receive(node);
            Assert.Equal(7, queue.Count);
            Assert.Equal(7, a.RelayPoint);
            Assert.Equal(6, b.RelayPoint);

            // The grants that were taken away do not come back when one owner connects again: neither the grant for all, nor the one that B made a moment ago.
            a.Send(new(forAll), PacketType.Connect);
            a.Send(new(node), PacketType.Connect);
            b.Receive(forAll);
            b.Receive(node);
            Assert.Equal(9, queue.Count);
            Assert.Equal(6, b.RelayPoint);
            a.Receive(forAll);
            a.Receive(node);
            Assert.Equal(11, queue.Count);
            Assert.Equal(3, a.RelayPoint);
        }
        finally
        {
            agent.Stop();
        }
    }

    [Fact]
    public void ANodeThatAnotherOwnerContactedIsLimitedLikeAnUnknownNode()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var agent = new RelayAgent(new TestRelayControl(), terminal);
        var queue = GetQueue(agent);
        using var a = this.CreateOwner(agent, InnerPort, 10);
        using var b = this.CreateOwner(agent, 12346, 10, allowUnknownIncoming: true); // As for an incoming circuit, which accepts connections.
        try
        {
            var node = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 34567));
            a.Send(new(node), PacketType.Connect);
            Assert.True(queue.TryDequeue(out var item));
            item.MemoryOwner.Return();

            // One packet in the restricted interval, and one relay point of B: the grant of A does not let the node use up the points of B.
            b.Exchange.LastRestrictedMics = Mics.FastSystem - Mics.FromMinutes(1);
            for (var i = 0; i < 5; i++)
            {
                b.Receive(node);
            }

            Assert.Single(queue);
            Assert.Equal(9, b.RelayPoint);

            // The owner of A is not limited.
            for (var i = 0; i < 5; i++)
            {
                a.Receive(node);
            }

            Assert.Equal(6, queue.Count);
            Assert.Equal(4, a.RelayPoint);
        }
        finally
        {
            agent.Stop();
        }
    }

    [Fact]
    public void TheGrantOfAnExchangeExpiresAlthoughAnotherExchangeRenewsItsOwn()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var agent = new RelayAgent(new TestRelayControl(), terminal);
        var queue = GetQueue(agent);
        using var a = this.CreateOwner(agent, InnerPort, 100);
        using var b = this.CreateOwner(agent, 12346, 100);
        try
        {
            var node = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 34567));
            a.Send(new(node), PacketType.Connect);
            b.Send(new(node), PacketType.Connect);
            var endPointItem = GetEndPointItem(agent, node);
            var granters = GetGranters(endPointItem)!;
            Assert.Equal(new[] { a.Outer, b.Outer, }.Order(), granters.Keys.Order());

            // A packet of an owner that is not the packet of a client renews the grant of its exchange, and no other grant.
            var recent = Mics.FastSystem - Mics.FromSeconds(30); // Half of the retention time, so that a slow machine does not let it expire during the test.
            granters[a.Outer] = recent;
            granters[b.Outer] = recent;
            a.Send(new(node), PacketType.ProtectedResponse);
            Assert.True(granters[a.Outer] > recent);
            Assert.Equal(recent, granters[b.Outer]);

            // The owner of A has been silent for more than a minute, while the owner of B kept sending.
            var expired = Mics.FastSystem - Mics.FromSeconds(61);
            granters[a.Outer] = expired;
            Drain();
            a.Receive(node);
            Assert.Empty(queue);
            b.Receive(node);
            Assert.Single(queue);

            // An expired grant is not renewed, and its packet does not renew the time of the latest grant either, which keeps the endpoint in the cache. The next packet of a client makes a new one.
            var unrestrictedMics = endPointItem.GetType().GetProperty("UnrestrictedMics")!;
            unrestrictedMics.SetValue(endPointItem, recent);
            a.Send(new(node), PacketType.ProtectedResponse);
            Assert.Equal(expired, granters[a.Outer]);
            Assert.Equal(recent, unrestrictedMics.GetValue(endPointItem));
            a.Receive(node);
            Assert.Equal(2, queue.Count);
            a.Send(new(node), PacketType.Protected);
            a.Receive(node);
            Assert.Equal(4, queue.Count);

            // When the last grant has expired, the node is restricted for all exchanges.
            granters[a.Outer] = expired;
            granters[b.Outer] = expired;
            unrestrictedMics.SetValue(endPointItem, expired);
            Drain();
            a.Receive(node);
            b.Receive(node);
            Assert.Empty(queue);
            Assert.Null(GetGranters(endPointItem));
            Assert.False(agent.GetEndPoint_NotThreadSafe(new(node), RelayAgent.EndpointOperation.Lookup).Unrestricted);

            void Drain()
            {
                while (queue.TryDequeue(out var item))
                {
                    item.MemoryOwner.Return();
                }
            }
        }
        finally
        {
            agent.Stop();
        }
    }

    [Fact]
    public void ANewExchangeDoesNotInheritTheGrantsOfAnExchangeThatHadItsRelayId()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var agent = new RelayAgent(new TestRelayControl(), terminal);
        var queue = GetQueue(agent);
        using var a = this.CreateOwner(agent, InnerPort, 10);
        try
        {
            var node = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 34567));
            a.Send(new(node), PacketType.Connect);
            Assert.Single(queue);

            // Whatever relay id the next exchange gets, an exchange that is gone has used it for this node a moment ago.
            var granters = GetGranters(GetEndPointItem(agent, node))!;
            var granted = granters[a.Outer];
            for (var i = 1; i <= ushort.MaxValue; i++)
            {
                granters[(ushort)i] = granted;
            }

            using var b = this.CreateOwner(agent, 12346, 10);
            Assert.False(granters.ContainsKey(b.Outer));
            Assert.Equal(ushort.MaxValue - 1, granters.Count);
            b.Receive(node);
            Assert.Single(queue);
            Assert.Equal(10, b.RelayPoint);

            // The exchange that made the grant keeps it.
            a.Receive(node);
            Assert.Equal(2, queue.Count);
        }
        finally
        {
            agent.Stop();
        }
    }

    [Fact]
    public void ExpiredGrantsAreRemovedWhenAnotherExchangeMakesAGrant()
    {
        const int Stale = 1_000;
        var terminal = this.fixture.NetUnit.NetTerminal;
        var agent = new RelayAgent(new TestRelayControl(), terminal);
        using var a = this.CreateOwner(agent, InnerPort, 10);
        using var b = this.CreateOwner(agent, 12346, 10);
        using var c = this.CreateOwner(agent, 12347, 10);
        try
        {
            var node = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 34567));
            a.Send(new(node), PacketType.Connect);
            var endPointItem = GetEndPointItem(agent, node);
            var granters = GetGranters(endPointItem)!;

            // Exchanges that are gone have left their grants, and the last search for expired grants was more than a minute ago.
            var expired = Mics.FastSystem - Mics.FromSeconds(61);
            AddStale();
            SetField(endPointItem, "granterCleanupMics", expired);
            b.Send(new(node), PacketType.Connect);
            Assert.Equal(new[] { a.Outer, b.Outer, }.Order(), granters.Keys.Order());

            // The search does not run for every grant: it would cost time that grows with the number of exchanges for each of them.
            AddStale();
            c.Send(new(node), PacketType.Connect);
            Assert.Equal(Stale + 3, granters.Count);

            void AddStale()
            {
                var added = 0;
                for (ushort i = 1; added < Stale; i++)
                {
                    if (i != a.Outer && i != b.Outer && i != c.Outer)
                    {
                        granters[i] = expired;
                        added++;
                    }
                }
            }
        }
        finally
        {
            agent.Stop();
        }
    }

    #endregion

    #region Unresolvable addresses

    [Fact]
    public void AddressesWithoutAnEndpointAreNeitherCachedNorGranted()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var agent = new RelayAgent(new TestRelayControl(), terminal);
        var queue = GetQueue(agent);
        using var owner = this.CreateOwner(agent, InnerPort, 10);
        try
        {
            // A connection of the owner, with its grant.
            var node = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 34567));
            owner.Send(new(node), PacketType.Connect);
            Assert.Single(queue);
            Assert.Equal(9, owner.RelayPoint);
            Assert.Equal(1, CountEndpoints(agent));

            // Addresses to which nothing can be sent: without a port, or without an IP address. More of them than the cache has entries.
            var addresses = Enumerable.Range(0, 150).Select(i => (i % 3) switch
            {
                0 => new NetAddress((uint)(i + 1), 0, 0, 0),
                1 => new NetAddress(0, (ulong)(i + 1), 1, 0),
                _ => new NetAddress(0, 0, 0, (ushort)(i + 2)), // Port 1 is NetAddress.Relay, the relay itself.
            }).ToArray();
            foreach (var x in addresses)
            {
                owner.Send(x, PacketType.Connect);
            }

            // Nothing was forwarded or charged, and they have not taken the place of the real endpoint in the cache.
            Assert.Single(queue);
            Assert.Equal(9, owner.RelayPoint);
            Assert.Equal(1, CountEndpoints(agent));
            Assert.True(agent.GetEndPoint_NotThreadSafe(new(node), RelayAgent.EndpointOperation.Lookup).Unrestricted);
            owner.Receive(node, PacketType.ConnectResponse);
            Assert.Equal(2, queue.Count);

            // They hold no grant, whoever asks for it.
            foreach (var x in addresses)
            {
                var result = agent.GetEndPoint_NotThreadSafe(x, RelayAgent.EndpointOperation.SetUnrestricted);
                Assert.Null(result.EndPoint);
                Assert.False(result.Unrestricted);
                Assert.False(agent.GetEndPoint_NotThreadSafe(x, RelayAgent.EndpointOperation.None).Unrestricted);
            }

            Assert.Equal(1, CountEndpoints(agent));
        }
        finally
        {
            agent.Stop();
        }
    }

    #endregion

    #region Exchange limit

    [Fact]
    public async Task ARelayKeepsHalfOfTheRelayIdsFree()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        using var server = this.CreateServer();
        var block = new AssignRelayBlock(false, false);
        var agent = new RelayAgent(new TestRelayControl { MaxRelayExchanges = int.MaxValue, }, terminal);
        var limited = new RelayAgent(new TestRelayControl { MaxRelayExchanges = 3, }, terminal);
        try
        {
            // An exchange uses two relay ids. Without free ids, the search for one would not end, and it holds the lock of the relay.
            var task = Task.Run(() => AddUntilRejected(agent, RelayAgent.MaxExchanges + 1), TestContext.Current.CancellationToken);
            var result = await task.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
            Assert.Equal((RelayAgent.MaxExchanges, RelayResult.RelayExchangeLimit), result);
            Assert.Equal(RelayAgent.MaxExchanges, agent.NumberOfExchanges);

            // A lower limit of the relay control applies as before.
            Assert.Equal((3, RelayResult.RelayExchangeLimit), AddUntilRejected(limited, 10));
            Assert.Equal(3, limited.NumberOfExchanges);

            (int Added, RelayResult Result) AddUntilRejected(RelayAgent target, int count)
            {
                for (var i = 0; i < count; i++)
                {
                    server.InnerRelayId = 0; // One connection stands for the connections of all owners.
                    var added = target.AddExchange(server, block, out _, out _);
                    if (added != RelayResult.Success)
                    {
                        return (i, added);
                    }
                }

                return (count, RelayResult.Success);
            }
        }
        finally
        {
            agent.Stop();
            limited.Stop();
        }
    }

    #endregion

    #region Salts

    [Fact]
    public void TheSaltsOfACircuitCountUpWithTheHighestBitClear()
    {// A salt that counts up does not repeat before 2^31 packets. Of 100,000 random salts, one for each relay point of an exchange,
     // two were the same with a probability of 69 %, and with them the nonces of both encryption layers.
        using var client = this.CreateClient();
        var key = CreateKey(new(false, false), 1, 2, client);
        PacketTerminal.CreatePacket(1, new PingPacket("inside"), out var content);
        try
        {
            var previous = 0u;
            for (var i = 0; i < 100_000; i++)
            {
                Assert.True(key.TryEncrypt(-1, NetAddress.Relay, content.Span, out var encrypted, out _));
                var salt = MemoryMarshal.Read<uint>(encrypted.Span.Slice(SaltOffset));
                encrypted.Return();
                if (salt >= RelaySalt.RelayBit || (i > 0 && salt != ((previous + 1) & RelaySalt.ValueMask)))
                {
                    Assert.Fail($"Packet {i}: the salt {salt:X8} does not follow {previous:X8}.");
                }

                previous = salt;
            }
        }
        finally
        {
            content.Return();
        }
    }

    [Fact]
    public void TheSaltsOfARelayCountUpWithTheHighestBitSet()
    {// The relay encrypts with the keys of the owner of the exchange, so its salts must differ from those of the owner as well.
        const int Count = 5_000;
        var terminal = this.fixture.NetUnit.NetTerminal;
        var agent = new RelayAgent(new TestRelayControl(), terminal);
        var queue = GetQueue(agent);
        using var owner = this.CreateOwner(agent, InnerPort, Count);
        try
        {
            var node = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 23456));
            agent.GetEndPoint_NotThreadSafe(new(node), RelayAgent.EndpointOperation.SetUnrestricted);
            var previous = 0u;
            for (var i = 0; i < Count; i++)
            {
                owner.Receive(node);
                Assert.True(queue.TryDequeue(out var item));
                var salt = MemoryMarshal.Read<uint>(item.MemoryOwner.Span.Slice(SaltOffset));
                item.MemoryOwner.Return();
                if (salt < RelaySalt.RelayBit || (i > 0 && salt != (((previous + 1) & RelaySalt.ValueMask) | RelaySalt.RelayBit)))
                {
                    Assert.Fail($"Packet {i}: the salt {salt:X8} does not follow {previous:X8}.");
                }

                previous = salt;
            }
        }
        finally
        {
            agent.Stop();
        }
    }

    [Fact]
    public void TheHighestBitOfASaltTellsWhoCreatedItAlsoWhenTheCounterWraps()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var agent = new RelayAgent(new TestRelayControl(), terminal);
        using var owner = this.CreateOwner(agent, InnerPort, 10);
        try
        {
            var salt = new RelaySalt();
            SetField(salt, "value", 0x7FFF_FFFEu);
            Assert.Equal(0x7FFF_FFFFu, salt.Next());
            Assert.Equal(0u, salt.Next());
            Assert.Equal(1u, salt.Next());
            SetField(salt, "value", 0xFFFF_FFFEu);
            Assert.Equal(0x7FFF_FFFFu, salt.Next());
            Assert.Equal(0u, salt.Next());

            var exchange = owner.Exchange;
            SetField(exchange, "salt", 0x7FFF_FFFFu);
            Assert.Equal(0xFFFF_FFFFu, exchange.NewSalt());
            Assert.Equal(0x8000_0000u, exchange.NewSalt());
            Assert.Equal(0x8000_0001u, exchange.NewSalt());
            SetField(exchange, "salt", 0xFFFF_FFFFu);
            Assert.Equal(0xFFFF_FFFFu, exchange.NewSalt());
            Assert.Equal(0x8000_0000u, exchange.NewSalt());
        }
        finally
        {
            agent.Stop();
        }
    }

    [Fact]
    public void ConcurrentSendersGetDifferentSalts()
    {
        const int Senders = 4;
        const int Count = 100_000;
        using var client = this.CreateClient();
        var block = new AssignRelayBlock(false, false);
        var nodes = new RelayNode.GoshujinClass();
        nodes.Add(new(block, new(RelayResult.Success, 1, 2, 10, 1000, null), client));

        // Two snapshots of the keys of a circuit, as before and after a relay was added. They count together.
        var counter = new RelaySalt();
        var keys = new[] { new RelayKey(nodes, counter), new RelayKey(nodes, counter), };
        var first = GetSalt(keys[0]);
        Assert.Equal((first + 1) & RelaySalt.ValueMask, GetSalt(keys[1]));
        Assert.Equal((first + 2) & RelaySalt.ValueMask, GetSalt(keys[0]));

        // Several threads send through a circuit at the same time.
        var start = counter.Next();
        var salts = new uint[Senders][];
        Parallel.For(0, Senders, i =>
        {
            var array = new uint[Count];
            for (var j = 0; j < array.Length; j++)
            {
                array[j] = counter.Next();
            }

            salts[i] = array;
        });

        var distances = salts.SelectMany(x => x).Select(x => (x - start) & RelaySalt.ValueMask).Order().ToArray();
        for (var i = 0; i < distances.Length; i++)
        {
            if (distances[i] != i + 1)
            {// Neither twice, nor left out.
                Assert.Fail($"The salt {i + 1} after the start is missing; found {distances[i]}.");
            }
        }

        // A key without a circuit counts for itself.
        var single = new RelayKey(nodes);
        first = GetSalt(single);
        Assert.Equal((first + 1) & RelaySalt.ValueMask, GetSalt(single));
    }

    [Fact]
    public async Task TheKeysOfACircuitShareOneSaltCounter()
    {// Client (NetTerminal) -> Relay (Alternative) -> Relay (Alternative)
        const uint MaxDistance = 100_000; // The packets that the circuit itself sent in between.
        var terminal = this.fixture.NetUnit.NetTerminal;
        var seedKey = SeedKey.NewSignature();
        Assert.IsType<CertificateRelayControl>(terminal.RelayControl).SetCertificatePublicKey(seedKey.GetSignaturePublicKey());
        var circuit = terminal.OutgoingCircuit;
        try
        {
            await this.AddRelay(circuit, seedKey);
            var key1 = circuit.RelayKey;
            var salt1 = GetSalt(key1);

            // The first relay keeps its keys when the circuit gets a second relay. A new counter with these keys could repeat a salt.
            await this.AddRelay(circuit, seedKey);
            var key2 = circuit.RelayKey;
            Assert.NotSame(key1, key2);
            Assert.Equal(2, key2.NumberOfRelays);
            Assert.Equal(key1.FirstKeyAndNonce, key2.FirstKeyAndNonce);
            Assert.Equal(key1.EmbryoKeyArray[0], key2.EmbryoKeyArray[0]);

            var salt2 = GetSalt(key2);
            Assert.InRange((salt2 - salt1) & RelaySalt.ValueMask, 1u, MaxDistance);
            var salt3 = GetSalt(key1); // A sender that still has the previous keys.
            Assert.InRange((salt3 - salt2) & RelaySalt.ValueMask, 1u, MaxDistance);
        }
        finally
        {
            await circuit.Close();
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

    private static object GetEndPointItem(RelayAgent agent, NetEndpoint endpoint)
    {// The entry of the endpoint cache. Its type is private.
        return GetField<IEnumerable>(agent, "endPointCache").Cast<object>().Single(x => endpoint.EndPoint!.Equals(x.GetType().GetProperty("EndPoint")!.GetValue(x)));
    }

    private static Dictionary<ushort, long>? GetGranters(object endPointItem)
    {// The outer relay id of each exchange that granted the endpoint, and the time of its last grant.
        return GetField<Dictionary<ushort, long>?>(endPointItem, "granters");
    }

    private static RelayExchange GetExchange(RelayAgent agent, ushort relayId)
    {
        var items = GetField<RelayExchange.GoshujinClass>(agent, "items");
        using (items.LockObject.EnterScope())
        {
            return items.RelayIdChain.FindFirst(relayId)!;
        }
    }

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

    private static uint GetSalt(RelayKey key)
    {// The salt of the next packet that the owner of the circuit sends.
        var packet = Encrypt(key, NetAddress.Relay);
        try
        {
            return MemoryMarshal.Read<uint>(packet.Span.Slice(SaltOffset));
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

    private async Task AddRelay(RelayCircuit circuit, SeedKey seedKey)
    {// The request, the certificate and the response, as an application sends them. The relay is the alternative terminal.
        var terminal = this.fixture.NetUnit.NetTerminal;
        using var relayConnection = await terminal.ConnectForRelay(Alternative.NetNode, false, circuit.NumberOfRelays);
        Assert.NotNull(relayConnection);
        var block = circuit.NewAssignRelayBlock();
        var token = new CertificateToken<AssignRelayBlock>(block);
        relayConnection.SignWithSalt(token, seedKey);
        var assignment = await relayConnection.SendAndReceive<CertificateToken<AssignRelayBlock>, AssignRelayResponse>(token, 0, TestContext.Current.CancellationToken);
        Assert.Equal(NetResult.Success, assignment.Result);
        Assert.Equal(RelayResult.Success, await circuit.AddRelay(block, assignment.Value!, relayConnection));
    }

    private void FillSendQueue(RelayAgent agent)
    {// The exchange of another owner, whose datagrams nothing takes out of the queue.
        using var filler = this.CreateOwner(agent, FillerPort, RelayAgent.MaxSendItems);
        var queue = GetQueue(agent);
        var destination = new NetAddress(IPAddress.Loopback, 34999);
        for (var i = queue.Count; i < RelayAgent.MaxSendItems; i++)
        {
            filler.Send(destination, PacketType.Connect);
        }

        Assert.Equal(RelayAgent.MaxSendItems, queue.Count);
    }

    private Owner CreateOwner(RelayAgent agent, ushort port, long relayPoint, bool allowUnknownIncoming = false)
        => new(agent, this.CreateClient(port: port), this.CreateServer(port: port), relayPoint, allowUnknownIncoming);

    private ClientConnection CreateClient(ushort port = InnerPort, byte embryo = 0)
    {// Created without a handshake. Both sides of a connection get the same embryo, so the owner and the relay derive the same keys.
        var terminal = this.fixture.NetUnit.NetTerminal;
        var connection = new ClientConnection(terminal.PacketTerminal, terminal.ConnectionTerminal, port, Alternative.NetNode, new(0, new IPEndPoint(IPAddress.Loopback, port)));
        connection.Initialize(new ConnectionAgreement(), CreateEmbryo(embryo));
        return connection;
    }

    private ServerConnection CreateServer(ushort port = InnerPort)
    {// The other side of CreateClient().
        var terminal = this.fixture.NetUnit.NetTerminal;
        var connection = new ServerConnection(terminal.PacketTerminal, terminal.ConnectionTerminal, port, Alternative.NetNode, new(0, new IPEndPoint(IPAddress.Loopback, port)));
        connection.Initialize(new ConnectionAgreement(), CreateEmbryo(0));
        return connection;
    }

    /// <summary>
    /// The owner of an exchange: the node that asked the relay for it, with its keys and both sides of its connection to the relay.
    /// </summary>
    private sealed class Owner : IDisposable
    {
        private readonly RelayAgent agent;
        private readonly ClientConnection client;
        private readonly ServerConnection server;

        public Owner(RelayAgent agent, ClientConnection client, ServerConnection server, long relayPoint, bool allowUnknownIncoming)
        {
            this.agent = agent;
            this.client = client;
            this.server = server;
            var block = new AssignRelayBlock(false, allowUnknownIncoming);
            Assert.Equal(RelayResult.Success, agent.AddExchange(server, block, out var inner, out var outer, relayPoint));
            this.Inner = inner;
            this.Outer = outer;
            this.Key = CreateKey(block, inner, outer, client);
            this.Exchange = GetExchange(agent, inner);
        }

        public ushort Inner { get; }

        public ushort Outer { get; }

        public RelayKey Key { get; }

        public RelayExchange Exchange { get; }

        public NetEndpoint Endpoint => this.server.DestinationEndpoint;

        public long RelayPoint => this.Exchange.RelayPoint;

        public void Send(NetAddress destination, PacketType packetType)
        {// The owner -> the relay -> another node.
            var packet = Encrypt(this.Key, destination, packetType);
            try
            {
                Assert.False(this.agent.ProcessRelay(this.Endpoint, this.Inner, packet, out _));
            }
            finally
            {
                packet.Return();
            }
        }

        public void Receive(NetEndpoint source, PacketType packetType = PacketType.Ping)
        {// Another node -> the relay -> the owner. The relay forwards the packet or drops it.
            PacketTerminal.CreatePacket(1, new PingPacket("outside"), out var packet);
            BitConverter.TryWriteBytes(packet.Span.Slice(sizeof(ushort)), this.Outer);
            BitConverter.TryWriteBytes(packet.Span.Slice(PacketTypeOffset), (ushort)packetType);
            try
            {
                Assert.False(this.agent.ProcessRelay(source, this.Outer, packet, out _));
            }
            finally
            {
                packet.Return();
            }
        }

        public void Dispose()
        {
            this.client.Dispose();
            this.server.Dispose();
        }
    }

    private sealed class TestRelayControl : IRelayControl
    {
        public int MaxRelayExchanges { get; init; } = 100;

        public long DefaultRelayRetensionMics => Mics.FromMinutes(5);

        public long DefaultMaxRelayPoint => 1_000_000;

        public long DefaultRestrictedIntervalMics => Mics.FromSeconds(30);
    }
}
