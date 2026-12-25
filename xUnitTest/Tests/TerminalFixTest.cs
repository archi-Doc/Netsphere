// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Arc.Collections;
using Arc.Crypto;
using Arc.Threading;
using Arc.Unit;
using Microsoft.Extensions.DependencyInjection;
using Netsphere;
using Netsphere.Core;
using Netsphere.Crypto;
using Netsphere.Packet;
using Netsphere.Relay;
using Netsphere.Stats;
using Tinyhand;
using Xunit;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// The frames that connections send through <see cref="PacketTerminal"/> during a flood, the round-trip time of a request that keeps its packet id, and what a handshake tells, records and reuses.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class TerminalFixTest
{
    private const int HashOffset = 4; // After the source and destination relay ids.
    private const int TypeOffset = HashOffset + sizeof(uint);
    private const int IdOffset = TypeOffset + sizeof(ushort);
    private const long EarlierMics = 100_000_000; // The first attempt was sent 100 seconds ago.
    private const int DestinationLimit = PacketTerminal.MaxQueuedFrames / PacketTerminal.FrameDestinationShare; // The frames that can wait for one destination.

    private readonly NetFixture fixture;

    public TerminalFixTest(NetFixture fixture) => this.fixture = fixture;

    private NetTerminal NetTerminal => this.fixture.NetUnit.NetTerminal;

    #region Frames of the connections

    [Fact]
    public void TheQueueOfFramesIsLimited()
    {
        var packets = this.CreatePacketTerminal(); // Nothing sends its packets.
        var owners = new List<BytePool.RentedArray>();
        try
        {
            // The frames of many connections, more than the terminal keeps.
            var accepted = 0;
            for (var i = 0; i < PacketTerminal.MaxQueuedFrames + 1_000; i++)
            {
                if (packets.SendPacketWithoutRelay(CreateEndpoint(i), CreateFrame((ulong)(i + 1), owners), null, false) == NetResult.Success)
                {
                    accepted++;
                }
            }

            // The rest was dropped like lost datagrams.
            Assert.InRange(accepted, PacketTerminal.MaxQueuedFrames * 9 / 10, PacketTerminal.MaxQueuedFrames);
            Assert.Equal(accepted, PacketTerminalAccess.GetPackets(packets).Length);
        }
        finally
        {
            packets.Stop();
        }

        Assert.All(owners, x => Assert.Equal(0, x.ReferenceCount)); // Also the memory of the dropped frames.
    }

    [Fact]
    public void FramesAndRepliesLeaveAPartOfEachRound()
    {
        const int Count = 4 * NetConstants.SendCapacityPerRound;
        const ulong RequestId = 1_000_000;

        var packets = this.CreatePacketTerminal();
        var sender = this.CreateSender();
        var queue = GetField<Queue<NetSender.Item>>(sender, "itemsIpv4");
        var owners = new List<BytePool.RentedArray>();
        try
        {
            // More frames of the connections than a round can send.
            for (var i = 0; i < Count; i++)
            {
                Assert.Equal(NetResult.Success, packets.SendPacketWithoutRelay(CreateEndpoint(i), CreateFrame((ulong)(i + 1), owners), null, false));
            }

            // A round sends their share. The rest is for the acknowledgements and the genes of the connections, which are sent after the packets.
            packets.ProcessSend(sender);
            Assert.Equal(PacketTerminal.FrameCapacityPerRound, queue.Count);
            Assert.True(sender.CanSend);
            Assert.Equal(NetConstants.SendCapacityPerRound - PacketTerminal.FrameCapacityPerRound, sender.SendCapacity - sender.SendCount);

            // Requests of other nodes arrive at the same time, and each of them gets a reply.
            for (var i = 0; i < Count; i++)
            {
                var endpoint = CreateEndpoint(i);
                PacketTerminal.CreatePacket((ulong)(i + 1), new PingPacketResponse(endpoint, "reply", 0), out var reply);
                owners.Add(reply.Owner!);
                Assert.Equal(NetResult.Success, packets.SendPacketWithoutRelay(endpoint, reply, null));
            }

            // Frames and replies together do not use the whole round either. The frames are sent first.
            var sent = SendRound();
            Assert.Equal(NetConstants.SendCapacityPerRound - PacketTerminal.ReservedCapacityPerRound, sent.Length);
            Assert.All(sent.Take(PacketTerminal.FrameCapacityPerRound), x => Assert.Equal((ushort)PacketType.Ping, x.Type));
            Assert.All(sent.Skip(PacketTerminal.FrameCapacityPerRound), x => Assert.Equal((ushort)PacketType.PingResponse, x.Type));
            Assert.True(sender.CanSend);

            // A request of this node is sent in the same round. It waits neither for the frames nor for the replies.
            PacketTerminal.CreatePacket(RequestId, new PingPacket("request"), out var request);
            owners.Add(request.Owner!);
            Assert.Equal(NetResult.Success, packets.SendPacketWithoutRelay(CreateEndpoint(0), request, new(TaskCreationOptions.RunContinuationsAsynchronously)));
            sent = SendRound();
            Assert.Equal(NetConstants.SendCapacityPerRound - PacketTerminal.ReservedCapacityPerRound, sent.Length);
            Assert.Equal(((ushort)PacketType.Ping, RequestId), sent[PacketTerminal.FrameCapacityPerRound]);
            Assert.Equal(PacketTerminal.ReservedCapacityPerRound, sender.SendCapacity - sender.SendCount);
        }
        finally
        {
            sender.Stop();
            packets.Stop();
        }

        Assert.All(owners, x => Assert.Equal(0, x.ReferenceCount));

        (ushort Type, ulong Id)[] SendRound()
        {
            var sentBefore = queue.Count;
            PrepareRound(sender);
            packets.ProcessSend(sender);
            return queue.Skip(sentBefore).Select(x => (BitConverter.ToUInt16(x.MemoryOwner.Span.Slice(TypeOffset)), BitConverter.ToUInt64(x.MemoryOwner.Span.Slice(IdOffset)))).ToArray();
        }
    }

    [Fact]
    public void TheFramesOfOnePeerDoNotFillTheQueue()
    {
        const ulong OtherId = 1_000_000;

        var packets = this.CreatePacketTerminal();
        var sender = this.CreateSender();
        var queue = GetField<Queue<NetSender.Item>>(sender, "itemsIpv4");
        var owners = new List<BytePool.RentedArray>();
        var peer = CreateEndpoint(0);
        var other = CreateOtherDestination(peer);
        try
        {
            // A peer makes this node create a frame for each of its packets (a response to every knock, an acknowledgement of every small block), faster than the frames can be sent.
            for (var i = 0; i < 2 * PacketTerminal.MaxQueuedFrames; i++)
            {
                Send(peer, 1);
            }

            // Its frames use a part of the queue only. The others were dropped like lost datagrams.
            Assert.InRange(PacketTerminalAccess.GetPackets(packets).Length, PacketTerminal.FrameCapacityPerRound, DestinationLimit);

            // The frame of another connection is accepted, and it is sent after a few rounds although the peer continues.
            Assert.Equal(NetResult.Success, Send(other, OtherId));
            var rounds = 0;
            while (!queue.Any(x => BitConverter.ToUInt64(x.MemoryOwner.Span.Slice(IdOffset)) == OtherId))
            {
                Assert.True(++rounds <= (DestinationLimit / PacketTerminal.FrameCapacityPerRound) + 1, "The frame waits behind the frames of the other peer.");
                SendRound();
                for (var i = 0; i < 4 * NetConstants.SendCapacityPerRound; i++)
                {
                    Send(peer, 1);
                }
            }

            // The peers behind a relay share its address, but not their part of the queue.
            Assert.NotEqual(NetResult.Success, Send(peer, 1));
            Assert.Equal(NetResult.Success, Send(new(7, peer.EndPoint), 2));

            // The frames that were sent make room: the peer is served again.
            while (PacketTerminalAccess.GetPackets(packets).Length > 0)
            {
                SendRound();
            }

            Assert.Equal(NetResult.Success, Send(peer, 1));
        }
        finally
        {
            sender.Stop();
            packets.Stop();
        }

        Assert.All(owners, x => Assert.Equal(0, x.ReferenceCount));

        NetResult Send(NetEndpoint endpoint, ulong id)
            => packets.SendPacketWithoutRelay(endpoint, CreateFrame(id, owners), null, false);

        void SendRound()
        {
            PrepareRound(sender);
            packets.ProcessSend(sender);
        }
    }

    [Fact]
    public async Task AFloodOfKnocksDoesNotFillTheQueueOfFrames()
    {
        var terminal = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, this.NetTerminal);
        var packets = this.CreatePacketTerminal(); // The packet terminal of all connections of this test. Nothing sends its packets.
        var sender = this.CreateSender();
        var queue = GetField<Queue<NetSender.Item>>(sender, "itemsIpv4");
        try
        {
            var endpoint = CreateEndpoint(0);
            var client = this.AddConnection(terminal, packets, CreateNode(endpoint), endpoint, 1);
            using var server = new ServerConnection(client); // The peer of the client. Its frames go to the same packet terminal.

            // The client sends the first gene of a block, so that the server keeps a record of the transmission.
            var transmission = SendBlock(client, 2 * FirstGeneFrame.MaxGeneLength);
            terminal.ProcessSend(sender);
            Assert.NotEmpty(queue);
            server.ProcessReceive(queue.First().MemoryOwner);
            Assert.Empty(PacketTerminalAccess.GetPackets(packets));

            // Then it knocks without a pause, and the server answers each knock with a frame.
            var knock = new byte[KnockFrame.Length];
            BitConverter.TryWriteBytes(knock, (ushort)FrameType.Knock);
            BitConverter.TryWriteBytes(knock.AsSpan(sizeof(ushort)), transmission.TransmissionId);
            for (var i = 0; i < 2 * PacketTerminal.MaxQueuedFrames; i++)
            {
                Assert.True(client.CreatePacket(knock, out var packet));
                server.ProcessReceive(packet);
                packet.Return();
            }

            // The responses use a part of the queue only.
            var responses = PacketTerminalAccess.GetPackets(packets);
            Assert.InRange(responses.Length, PacketTerminal.FrameCapacityPerRound, DestinationLimit);
            Assert.All(responses, x => Assert.Equal(endpoint.EndPoint, x.EndPoint));

            // A round during the flood: the responses use their part of it, and the gene of another connection still leaves.
            var otherEndpoint = CreateOtherDestination(endpoint);
            var other = this.AddConnection(terminal, packets, CreateNode(otherEndpoint), otherEndpoint, 2);
            var otherTransmission = SendBlock(other, 100);
            var sent = queue.Count;
            PrepareRound(sender);
            packets.ProcessSend(sender);
            Assert.Equal(sent + PacketTerminal.FrameCapacityPerRound, queue.Count);
            terminal.ProcessSend(sender);
            Assert.Contains(queue.Skip(sent + PacketTerminal.FrameCapacityPerRound), x => x.EndPoint.Equals(otherEndpoint.EndPoint));

            // The other connection is closed. Its frame still has a place in the queue.
            var queued = PacketTerminalAccess.GetPackets(packets).Length;
            other.SendCloseFrame(default);
            var frames = PacketTerminalAccess.GetPackets(packets);
            Assert.Equal(queued + 1, frames.Length);
            Assert.Equal(otherEndpoint.EndPoint, frames.Last().EndPoint);
            otherTransmission.Dispose();
            transmission.Dispose();
        }
        finally
        {
            sender.Stop();
            await terminal.Terminate(TestContext.Current.CancellationToken);
            packets.Stop();
        }
    }

    [Fact]
    public async Task AFrameThroughACircuitIsCountedForItsDestinationWithoutAnEndpoint()
    {
        const int Count = 1_000;

        var terminal = this.NetTerminal;
        var packets = this.CreatePacketTerminal(); // It uses the outgoing circuit of the terminal, but nothing sends its packets.
        var circuit = terminal.OutgoingCircuit;
        var destination = new NetAddress(IPAddress.Parse("10.3.8.1"), IPAddress.Parse("fd00::3:8:1"), 12345);
        var other = Enumerable.Range(2, 100).Select(x => new NetAddress(new IPAddress(new byte[] { 10, 3, 8, (byte)x, }), 12345)).First(x => GetSlot(x) != GetSlot(new NetAddress(IPAddress.Parse("10.3.8.1"), 12345)));
        try
        {
            await AddRelay(terminal);

            // The frames of a relayed connection (an acknowledgement of every small block) are encrypted for the circuit and go to its first relay.
            // Beyond the part of their destination they are dropped, so they can be repeated without a sender.
            Send(destination, PacketTerminal.MaxQueuedFrames);
            var frames = PacketTerminalAccess.GetPackets(packets);
            Assert.InRange(frames.Length, PacketTerminal.FrameCapacityPerRound, DestinationLimit);
            Assert.All(frames, x => Assert.Equal(new IPEndPoint(IPAddress.Loopback, Alternative.Port), x.EndPoint));

            // The address family of the destination is selected without an endpoint object for each frame.
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            Send(destination, Count);
            allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
            Assert.True(allocated < Count * 16, $"{allocated / Count} bytes were allocated for each frame.");

            // The frames are counted for the address behind the circuit and not for the relay, so the frame of another relayed connection is accepted.
            Assert.Equal(NetResult.Success, SendOne(other));
        }
        finally
        {
            packets.Stop();
            await circuit.Close();
        }

        void Send(NetAddress address, int count)
        {
            for (var i = 0; i < count; i++)
            {
                SendOne(address);
            }
        }

        NetResult SendOne(NetAddress address)
            => packets.SendPacket(address, BytePool.Default.Rent(64).AsMemory(0, 64), null, 1, EndpointResolution.Ipv4, false);
    }

    [Fact]
    public void TheAddressOfOneFamilyIsTheAddressOfItsEndpoint()
    {
        var ipv4 = IPAddress.Parse("192.168.1.2");
        var ipv6 = IPAddress.Parse("2001:db8::1");
        NetAddress[] addresses =
        [
            new(ipv4, 1234), // IPv4 only
            new(ipv6, 1234), // IPv6 only
            new(ipv4, ipv6, 1234), // Both
            new(IPAddress.Parse("::ffff:192.168.1.2"), 1234), // An IPv4-mapped IPv6 address
            new(ipv4, ipv6, 0), // No port
            new(7, new NetAddress(ipv4, ipv6, 1234)), // With a relay id
            new(7, new NetAddress(ipv6, 1234)),
            default,
            NetAddress.Relay,
        ];

        foreach (var address in addresses)
        {
            foreach (var useIpv4 in new[] { true, false, })
            {
                // Before, the endpoint of the family was created, and an address from it again.
                NetEndpoint endpoint = default;
                var expected = useIpv4 ? address.TryCreateIpv4(ref endpoint) : address.TryCreateIpv6(ref endpoint);
                var selected = address;
                Assert.Equal(expected, PacketTerminal.TrySelectAddressFamily(ref selected, useIpv4));
                Assert.Equal(expected ? new NetAddress(endpoint) : address, selected);
            }
        }
    }

    #endregion

    #region Round-trip time of a request

    [Fact]
    public async Task ARequestThatKeepsItsIdIsMeasuredFromItsFirstAttempt()
    {
        var terminal = this.CreatePacketTerminal();
        terminal.RetransmissionTimeoutMics = long.MaxValue;
        var sender = this.CreateSender();
        var queue = GetField<Queue<NetSender.Item>>(sender, "itemsIpv4");
        var endpoint = new NetEndpoint(7, new IPEndPoint(IPAddress.Loopback, 12345)); // Addressed to a relay id: the datagram is sent again as it is, like a datagram through a circuit.
        var directEndpoint = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 12346));
        var completion = new TaskCompletionSource<NetResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var directCompletion = new TaskCompletionSource<NetResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        PacketTerminal.CreatePacket(42, new PingPacket("relay id"), out var request);
        PacketTerminal.CreatePacket(1000, new PingPacket("direct"), out var directRequest);
        var owners = new[] { request.Owner!, directRequest.Owner!, };
        Assert.Equal(NetResult.Success, terminal.SendPacketWithoutRelay(endpoint, request, completion));
        Assert.Equal(NetResult.Success, terminal.SendPacketWithoutRelay(directEndpoint, directRequest, directCompletion));
        try
        {
            terminal.ProcessSend(sender);
            foreach (var x in PacketTerminalAccess.GetPackets(terminal))
            {
                x.Request!.GetType().GetProperty("SentMics")!.SetValue(x.Request, Mics.FastSystem - EarlierMics);
            }

            // Exactly one retransmission of each request: the new send time ends the loop.
            terminal.RetransmissionTimeoutMics = 500_000;
            terminal.ProcessSend(sender);
            terminal.RetransmissionTimeoutMics = long.MaxValue;

            // The direct request has a new id for its second attempt. The other one cannot have it.
            Assert.Equal([42ul, 1000ul, 42ul, 1001ul], queue.Select(x => BitConverter.ToUInt64(x.MemoryOwner.Span.Slice(IdOffset))));

            // The next id belongs to an attempt of a direct request only. No attempt of this request has used it.
            Assert.Equal(1, ReceivePingResponse(terminal, endpoint, 43));
            Assert.False(completion.Task.IsCompleted);

            // The response may answer either attempt. The time since the first one is reported: it is never shorter than the round trip.
            Assert.Equal(2, ReceivePingResponse(terminal, endpoint, 42));
            var response = await completion.Task.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
            response.Return();
            Assert.Equal(NetResult.Success, response.Result);
            Assert.True(response.Additional >= EarlierMics, $"The round-trip time was {response.Additional}.");

            // The id of a direct request tells the attempt, and its time is exact.
            Assert.Equal(2, ReceivePingResponse(terminal, directEndpoint, 1001));
            response = await directCompletion.Task.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
            response.Return();
            Assert.Equal(NetResult.Success, response.Result);
            Assert.InRange(response.Additional, 0, EarlierMics - 1);
            Assert.Empty(PacketTerminalAccess.GetPackets(terminal));
        }
        finally
        {
            sender.Stop();
            terminal.Stop();
        }

        Assert.All(owners, x => Assert.Equal(0, x.ReferenceCount));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task TheRoundTripTimeOfARequestThatWasSentAgainWithItsId(bool sentAgain, bool handshake)
    {
        var terminal = this.CreatePacketTerminal();
        terminal.RetransmissionTimeoutMics = long.MaxValue;
        var sender = this.CreateSender();
        var address = new NetAddress(7, new NetAddress(IPAddress.Loopback, 12345)); // A relay id: the request keeps its packet id when it is sent again.
        var endpoint = new NetEndpoint(7, new IPEndPoint(IPAddress.Loopback, 12345));
        try
        {
            // The handshake of a connection asks whether the time is known. The public method reports a time in any case.
            var task = handshake
                ? terminal.SendAndReceiveCore<PingPacket, PingPacketResponse>(address, new PingPacket("rtt"), 0, TestContext.Current.CancellationToken, EndpointResolution.Ipv4, false, true)
                : terminal.SendAndReceive<PingPacket, PingPacketResponse>(address, new PingPacket("rtt"), 0, TestContext.Current.CancellationToken, EndpointResolution.Ipv4);
            terminal.ProcessSend(sender);
            var request = Assert.Single(PacketTerminalAccess.GetPackets(terminal));
            var id = BitConverter.ToUInt64(request.MemoryOwner.Span.Slice(IdOffset));
            if (sentAgain)
            {// Exactly one retransmission, 100 seconds after the first attempt.
                request.Request!.GetType().GetProperty("SentMics")!.SetValue(request.Request, Mics.FastSystem - EarlierMics);
                terminal.RetransmissionTimeoutMics = 500_000;
                terminal.ProcessSend(sender);
                terminal.RetransmissionTimeoutMics = long.MaxValue;
            }

            PacketTerminal.CreatePacket(id, new PingPacketResponse(endpoint, "response", 0), out var response);
            terminal.ProcessReceive(endpoint, 0, false, 0, (ushort)PacketType.PingResponse, response, Mics.FastSystem);
            response.Return();
            var result = await task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(NetResult.Success, result.Result);
            Assert.Equal("response", result.Value?.Message);
            if (!sentAgain)
            {// One attempt: the time is exact.
                Assert.InRange(result.RttMics, 0, EarlierMics - 1);
            }
            else if (handshake)
            {// The response does not tell which attempt it answers. Such a time must not become the first sample of a connection.
                Assert.Equal(PacketTerminal.UnknownRttMics, result.RttMics);
            }
            else
            {// The time since the first attempt: not shorter than the round trip.
                Assert.True(result.RttMics >= EarlierMics, $"The round-trip time was {result.RttMics}.");
            }
        }
        finally
        {
            sender.Stop();
            terminal.Stop();
        }
    }

    [Fact]
    public async Task AHandshakeThatWasSentAgainThroughACircuitGivesNoRoundTripTime()
    {// Client (NetTerminal) -> Relay (Alternative) -> link -> Server (Alternative)
        var terminal = this.NetTerminal;
        var packets = terminal.PacketTerminal;
        var (timeoutMics, resendCount) = (packets.RetransmissionTimeoutMics, packets.MaxResendCount);
        var circuit = terminal.OutgoingCircuit;
        using var link = new NetworkLink(new IPEndPoint(IPAddress.Loopback, Alternative.Port)) { DelayMilliseconds = 60, };
        var node = link.GetNode(Alternative.PublicKey);
        try
        {
            await AddRelay(terminal);

            // One attempt: the round trip of the handshake, 120 ms through the link, is the first sample of the connection.
            packets.RetransmissionTimeoutMics = long.MaxValue;
            using (var connection = await terminal.Connect(node, Connection.ConnectMode.NoReuse, 1))
            {
                Assert.NotNull(connection);
                Assert.InRange(connection.RttHint, 60_000, 1_000_000);
            }

            // The link loses the first attempt, and the same datagram is sent again: its packet id is inside the encryption of the circuit.
            // The response does not tell which attempt it answers, so the connection starts without a sample, like a server connection.
            packets.RetransmissionTimeoutMics = 30_000;
            packets.MaxResendCount = 1_000;
            using (var connection = await ConnectAfterLoss(() => terminal.Connect(node, Connection.ConnectMode.NoReuse, 1)))
            {
                Assert.NotNull(connection);
                Assert.Equal(0, connection.RttHint);
            }

            // The connection for the next relay of the circuit is made in the same way.
            using (var connection = await ConnectAfterLoss(() => terminal.ConnectForRelay(node, false, 1)))
            {
                Assert.NotNull(connection);
                Assert.Equal(0, connection.RttHint);
            }
        }
        finally
        {
            packets.RetransmissionTimeoutMics = timeoutMics;
            packets.MaxResendCount = resendCount;
            await circuit.Close();
        }

        async Task<ClientConnection?> ConnectAfterLoss(Func<Task<ClientConnection?>> connect)
        {
            link.Interrupted = true;
            var lost = link.LostFromClient;
            var task = connect();
            while (link.LostFromClient < lost + 2 && !task.IsCompleted)
            {// Two datagrams, because one of them can be the close frame of the previous connection: at least one attempt of the handshake is lost.
                await Task.Delay(1, TestContext.Current.CancellationToken);
            }

            link.Interrupted = false;
            return await task;
        }
    }

    #endregion

    #region Handshake

    [Fact]
    public void OnlyADirectHandshakeNamesItsSender()
    {
        var terminal = this.NetTerminal;
        var stats = terminal.NetStats;
        var ownNode = typeof(NetStats).GetProperty(nameof(NetStats.OwnNetNode))!;
        var previous = stats.OwnNetNode;
        try
        {
            // The node knows its public address of both families, so it tells them to the servers to which it connects.
            stats.SetOwnNetNodeForTest(new NetAddress(IPAddress.Parse("8.8.8.8"), IPAddress.Parse("2001:4860:4860::8888"), 50000), terminal.NodePublicKey);
            var own = stats.OwnNetNode;
            Assert.NotNull(own);
            Assert.Same(own, terminal.ConnectionTerminal.GetSourceNode(0));

            // The handshake is not encrypted for the server. Through a circuit it must tell neither the address nor the key of this node.
            Assert.Null(terminal.ConnectionTerminal.GetSourceNode(1));
            Assert.Null(terminal.ConnectionTerminal.GetSourceNode(5));

            // A node with the address of one family is not sent, as before.
            stats.SetOwnNetNodeForTest(new NetAddress(IPAddress.Parse("8.8.8.8"), 50000), terminal.NodePublicKey);
            Assert.Null(terminal.ConnectionTerminal.GetSourceNode(0));
        }
        finally
        {
            ownNode.SetValue(stats, previous);
        }
    }

    [Fact]
    public async Task AHandshakeThroughACircuitDoesNotNameItsSender()
    {// Client (NetTerminal) -> Relay (Alternative) -> line -> Server (Alternative)
        var terminal = this.NetTerminal;
        var stats = terminal.NetStats;
        var ownNode = typeof(NetStats).GetProperty(nameof(NetStats.OwnNetNode))!;
        var previous = stats.OwnNetNode;
        var circuit = terminal.OutgoingCircuit;
        try
        {
            await AddRelay(terminal);

            // The node knows its public address of both families.
            stats.SetOwnNetNodeForTest(new NetAddress(IPAddress.Parse("8.8.8.8"), IPAddress.Parse("2001:4860:4860::8888"), 50000), terminal.NodePublicKey);
            var own = stats.OwnNetNode;
            Assert.NotNull(own);

            // The last relay removes the last layer of the encryption: it and the server read the handshake. It must not tell them who connects.
            using (var line = new RecordingLine(new IPEndPoint(IPAddress.Loopback, Alternative.Port)))
            {
                using var connection = await terminal.Connect(line.GetNode(), Connection.ConnectMode.NoReuse, 1);
                Assert.NotNull(connection);
                var handshake = line.GetConnectPacket();
                Assert.Null(handshake.SourceNode);
                Assert.NotEqual(terminal.NodePublicKey, handshake.ClientPublicKey);
                Assert.Equal(2, await connection.GetService<IBasicService>().IncrementInt(1).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            }

            // A direct handshake names the node, so that the server can add it to its nodes.
            using (var line = new RecordingLine(new IPEndPoint(IPAddress.Loopback, Alternative.Port)))
            {
                using var connection = await terminal.Connect(line.GetNode(), Connection.ConnectMode.NoReuse);
                Assert.NotNull(connection);
                var handshake = line.GetConnectPacket();
                Assert.Equal(own, handshake.SourceNode);
                Assert.Equal(terminal.NodePublicKey, handshake.ClientPublicKey);
            }
        }
        finally
        {
            ownNode.SetValue(stats, previous);
            await circuit.Close();
        }
    }

    [Fact]
    public async Task TheSourceNodeOfAHandshakeIsRecordedByTheFirstAuthenticatedPacket()
    {
        var nodeControl = this.NetTerminal.NetStats.NodeControl;
        Assert.False(nodeControl.HasSufficientActiveNodes);

        var terminal = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, this.NetTerminal);
        using var clientKey = SeedKey.NewEncryption();
        var (endpoint, claimed) = CreateClaimedNode(clientKey);
        try
        {
            // The handshake names the key and the address of its sender. Anyone can send such a datagram, also with a forged address, so nothing is recorded yet.
            var count = nodeControl.CountActive;
            var (server, client) = this.PrepareConnection(terminal, clientKey, endpoint, claimed, 0);
            Assert.Equal(count, nodeControl.CountActive);
            Assert.Same(claimed, server.SourceNode);

            // The first packet that is encrypted with the key of the connection shows that the sender holds the key, and that it has received the response at the address.
            Assert.False(server.Authenticated);
            Receive(server, client);
            Assert.True(server.Authenticated);
            Assert.Equal(count + 1, nodeControl.CountActive);
            Assert.Null(server.SourceNode);

            // It is recorded once.
            Receive(server, client);
            Assert.Equal(count + 1, nodeControl.CountActive);
        }
        finally
        {
            nodeControl.ReportActiveNodeConnection(claimed, ConnectionResult.Failure); // Removes the node.
            await terminal.Terminate(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task TheSourceNodeOfAHandshakeThroughACircuitIsNotRecorded()
    {
        var nodeControl = this.NetTerminal.NetStats.NodeControl;
        Assert.False(nodeControl.HasSufficientActiveNodes);

        var terminal = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, this.NetTerminal);
        var circuit = this.NetTerminal.OutgoingCircuit;
        using var clientKey = SeedKey.NewEncryption();
        var (endpoint, claimed) = CreateClaimedNode(clientKey);
        try
        {
            await AddRelay(this.NetTerminal); // A handshake through a circuit of this node is accepted only while the circuit has the relay.

            // The same handshake, but it arrived through a relay. A relayed client does not name itself, and the endpoint is not its address.
            var count = nodeControl.CountActive;
            var (server, client) = this.PrepareConnection(terminal, clientKey, endpoint, claimed, 1);
            Assert.Equal(1, server.MinimumNumberOfRelays);
            Assert.Null(server.SourceNode);
            Receive(server, client);
            Assert.True(server.Authenticated);
            Assert.Equal(count, nodeControl.CountActive);
        }
        finally
        {
            nodeControl.ReportActiveNodeConnection(claimed, ConnectionResult.Failure);
            await terminal.Terminate(TestContext.Current.CancellationToken);
            await circuit.Close();
        }
    }

    [Fact]
    public async Task TheConnectionOfARelayCircuitIsNotReused()
    {
        var terminal = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, this.NetTerminal);
        var packets = this.CreatePacketTerminal(); // Collects the close frames.
        try
        {
            var address = new NetAddress(IPAddress.Parse("10.3.9.1"), 12345); // Nothing answers at this address, and nothing is sent to it.
            Assert.True(this.NetTerminal.NetStats.TryCreateEndpoint(ref address, EndpointResolution.PreferIpv6, out var endpoint));
            var node = new NetNode(address, Alternative.PublicKey);

            // The connection that ConnectForRelay() creates for the first relay of a circuit: direct, open, and made with the public key of the relay node.
            var control = this.AddConnection(terminal, packets, node, endpoint, 1);
            control.IsRelayControl = true;
            Assert.Equal(0, control.MinimumNumberOfRelays);
            Assert.Null(await terminal.Connect(node, Connection.ConnectMode.ReuseOnly));

            // The connection for a further relay goes through the circuit, like a relayed connection to the node.
            control.MinimumNumberOfRelays = 1;
            Assert.Null(await terminal.Connect(node, Connection.ConnectMode.ReuseOnly, 1));

            // After a refused assignment it stays behind until it is closed. It is not opened again for another user either.
            control.MinimumNumberOfRelays = 0;
            control.ChangeStateInternal(Connection.State.Closed);
            Assert.Null(await terminal.Connect(node, Connection.ConnectMode.ReuseOnly));
            Assert.True(control.IsClosed);
            control.ChangeStateInternal(Connection.State.Open);

            // A connection of the application to the same node is found beside it, although the other one is older and open.
            var ordinary = this.AddConnection(terminal, packets, node, endpoint, 2);
            Assert.Same(ordinary, await terminal.Connect(node, Connection.ConnectMode.ReuseOnly));

            // The same through the circuit.
            control.MinimumNumberOfRelays = 1;
            ordinary.MinimumNumberOfRelays = 1;
            Assert.Same(ordinary, await terminal.Connect(node, Connection.ConnectMode.ReuseOnly, 1));
        }
        finally
        {
            await terminal.Terminate(TestContext.Current.CancellationToken);
            packets.Stop();
        }
    }

    [Fact]
    public async Task ConnectDoesNotReturnTheConnectionOfConnectForRelay()
    {
        var terminal = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, this.NetTerminal); // No thread processes its connections. The handshake uses the packet terminal of the node.
        try
        {
            using var relay = await terminal.ConnectForRelay(Alternative.NetNode, false, 0, EndpointResolution.Ipv4);
            Assert.NotNull(relay);
            Assert.True(relay.IsRelayControl);
            Assert.True(relay.IsOpen);

            // The application also uses the relay node as an ordinary peer, while the relay is added or after its assignment was refused.
            Assert.Null(await terminal.Connect(Alternative.NetNode, Connection.ConnectMode.ReuseOnly, 0, EndpointResolution.Ipv4));
        }
        finally
        {
            await terminal.Terminate(TestContext.Current.CancellationToken);
        }
    }

    #endregion

    private static NetEndpoint CreateEndpoint(int index)
        => new(0, new IPEndPoint(new IPAddress(new byte[] { 10, 3, (byte)(index >> 8), (byte)index, }), 12345)); // Nothing is sent to these addresses.

    private static NetNode CreateNode(NetEndpoint endpoint)
        => new(new NetAddress(endpoint), Alternative.PublicKey);

    private static (NetEndpoint Endpoint, NetNode Node) CreateClaimedNode(SeedKey clientKey)
    {// What a client names as its own node: the key of the handshake, and public addresses of both families. The first one is the endpoint of the handshake.
        var ipv4 = IPAddress.Parse("8.8.4.4");
        var node = new NetNode(new NetAddress(ipv4, IPAddress.Parse("2001:4860:4860::8844"), 5000), clientKey.GetEncryptionPublicKey());
        Assert.True(node.Validate());
        return (new(0, new IPEndPoint(ipv4, 5000)), node);
    }

    private static NetEndpoint CreateOtherDestination(NetEndpoint endpoint)
    {// The terminal counts the frames by the hash of their destination, which is different in each process. Two destinations can share a counter.
        for (var i = 1; ; i++)
        {
            var other = CreateEndpoint(i);
            if (GetSlot(other) != GetSlot(endpoint))
            {
                return other;
            }
        }
    }

    private static int GetSlot(NetEndpoint endpoint)
        => PacketTerminal.GetFrameDestination(endpoint.EndPoint!, endpoint.RelayId) & (PacketTerminal.FrameDestinationSlots - 1);

    private static int GetSlot(NetAddress address)
        => PacketTerminal.GetFrameDestination(address) & (PacketTerminal.FrameDestinationSlots - 1);

    private static BytePool.RentedMemory CreateFrame(ulong id, List<BytePool.RentedArray> owners)
    {// The terminal does not read the content of a frame. The id tells the packets apart.
        PacketTerminal.CreatePacket(id, new PingPacket("frame"), out var frame);
        owners.Add(frame.Owner!);
        return frame;
    }

    private static int ReceivePingResponse(PacketTerminal terminal, NetEndpoint endpoint, ulong packetId)
    {// Returns the number of references to the received packet: 1 if the terminal ignored it, 2 if it passed the packet to the waiting request.
        PacketTerminal.CreatePacket(packetId, new PingPacketResponse(endpoint, "response", 0), out var response);
        try
        {
            terminal.ProcessReceive(endpoint, 0, false, 0, (ushort)PacketType.PingResponse, response, Mics.FastSystem);
            return response.Owner!.ReferenceCount;
        }
        finally
        {
            response.Return();
        }
    }

    private static void Receive(Connection connection, Connection peer)
    {// A knock for a transmission that does not exist: it only shows that the peer holds the key of the connection.
        var frame = new byte[KnockFrame.Length];
        BitConverter.TryWriteBytes(frame, (ushort)FrameType.Knock);
        BitConverter.TryWriteBytes(frame.AsSpan(sizeof(ushort)), 42u);
        Assert.True(peer.CreatePacket(frame, out var packet));
        connection.ProcessReceive(packet);
        packet.Return();
    }

    private static SendTransmission SendBlock(ClientConnection connection, int length)
    {
        var transmission = connection.TryCreateSendTransmission();
        Assert.NotNull(transmission);
        var memory = BytePool.Default.Rent(length).AsMemory(0, length);
        try
        {
            Assert.Equal(NetResult.Success, transmission.SendBlock(0, 1, memory, default));
        }
        finally
        {
            memory.Return();
        }

        return transmission;
    }

    private static async Task AddRelay(NetTerminal terminal)
    {// The alternative terminal becomes the first relay of the outgoing circuit. The caller closes the circuit.
        var seedKey = SeedKey.NewSignature();
        Assert.IsType<CertificateRelayControl>(terminal.RelayControl).SetCertificatePublicKey(seedKey.GetSignaturePublicKey());
        var circuit = terminal.OutgoingCircuit;
        using var relayConnection = await terminal.ConnectForRelay(Alternative.NetNode, false, 0);
        Assert.NotNull(relayConnection);
        var block = circuit.NewAssignRelayBlock();
        var token = new CertificateToken<AssignRelayBlock>(block);
        relayConnection.SignWithSalt(token, seedKey);
        var assignment = await relayConnection.SendAndReceive<CertificateToken<AssignRelayBlock>, AssignRelayResponse>(token, 0, TestContext.Current.CancellationToken);
        Assert.Equal(NetResult.Success, assignment.Result);
        Assert.Equal(RelayResult.Success, await circuit.AddRelay(block, assignment.Value!, relayConnection));
    }

    private static ServerConnection.GoshujinClass GetServerConnections(ConnectionTerminal terminal)
        => GetField<ServerConnection.GoshujinClass>(terminal, "serverConnections");

    private static T GetField<T>(object instance, string name)
        => (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

    private static void PrepareRound(NetSender sender)
        => typeof(NetSender).GetMethod("Prepare", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sender, null); // A new round with the full capacity.

    private PacketTerminal CreatePacketTerminal()
        => new(this.fixture.NetUnit.NetBase, this.NetTerminal, this.fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>().RootLogService.GetLogger<PacketTerminal>());

    private NetSender CreateSender()
    {// The sender is not started: the packets stay in its queues until Stop() returns them.
        var sender = new NetSender(this.NetTerminal, this.fixture.NetUnit.NetBase, this.fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>().RootLogService.GetLogger<NetSender>());
        PrepareRound(sender);
        return sender;
    }

    private ClientConnection AddConnection(ConnectionTerminal terminal, PacketTerminal packets, NetNode node, NetEndpoint endpoint, ulong connectionId)
    {// A connection without a handshake. Its frames go to the packet terminal of the test.
        var connection = new ClientConnection(packets, terminal, connectionId, node, endpoint);
        connection.Initialize(new ConnectionAgreement(), new byte[Connection.EmbryoSize]);
        var connections = GetField<ClientConnection.GoshujinClass>(terminal, "clientConnections");
        using (connections.LockObject.EnterScope())
        {
            connection.IncrementOpenCount();
            connection.Goshujin = connections;
        }

        return connection;
    }

    private (ServerConnection Server, ClientConnection Client) PrepareConnection(ConnectionTerminal terminal, SeedKey clientKey, NetEndpoint endpoint, NetNode? sourceNode, int relayNumber)
    {// Both sides of a connection, as the handshake creates them from the connect packet and its response. Nothing is sent.
        var serverKey = this.NetTerminal.NodePublicKey;
        var request = new ConnectPacket(clientKey.GetEncryptionPublicKey(), serverKey.GetHashCode(), sourceNode);
        var response = new ConnectPacketResponse(new ConnectionAgreement(), endpoint);
        Assert.True(terminal.PrepareServerSide(endpoint, request, response, relayNumber, null, false));
        var server = Assert.Single(GetServerConnections(terminal).ToArray());
        var client = terminal.PrepareClientSide(new NetNode(new NetAddress(endpoint), serverKey), endpoint, clientKey, serverKey, request, response);
        Assert.NotNull(client);
        return (server, client);
    }

    private sealed class RecordingLine : IDisposable
    {// Forwards the datagrams between a client and a server, and keeps those of the client.
        private readonly CancellationTokenSource cancellation = new();
        private readonly Socket front = CreateSocket(); // Faces the client.
        private readonly Socket back = CreateSocket(); // Faces the server.
        private readonly EndPoint server;
        private readonly ConcurrentQueue<byte[]> fromClient = new();
        private volatile EndPoint? client;

        public RecordingLine(EndPoint server)
        {
            this.server = server;
            _ = this.Forward(this.front, true);
            _ = this.Forward(this.back, false);
        }

        public NetNode GetNode()
            => new(new NetAddress(IPAddress.Loopback, (ushort)((IPEndPoint)this.front.LocalEndPoint!).Port), Alternative.PublicKey); // The client connects to this node in order to reach the server.

        public ConnectPacket GetConnectPacket()
        {// The handshake of the client, as the server receives it.
            var datagram = this.fromClient.First(x => x.Length > PacketHeader.Length && BitConverter.ToUInt16(x.AsSpan(TypeOffset)) == (ushort)PacketType.Connect);
            var packet = TinyhandSerializer.DeserializeObject<ConnectPacket>(datagram.AsSpan(PacketHeader.Length));
            Assert.NotNull(packet);
            return packet;
        }

        public void Dispose()
        {
            this.cancellation.Cancel();
            this.front.Dispose();
            this.back.Dispose();
        }

        private static Socket CreateSocket()
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            if (OperatingSystem.IsWindows())
            {// A datagram to a closed port must not fail the next receive (SIO_UDP_CONNRESET).
                socket.IOControl(unchecked((int)0x9800000C), [0], null);
            }

            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            return socket;
        }

        private async Task Forward(Socket source, bool fromClient)
        {
            var buffer = new byte[2048];
            try
            {
                while (true)
                {
                    var r = await source.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), this.cancellation.Token).ConfigureAwait(false);
                    var datagram = buffer.AsSpan(0, r.ReceivedBytes).ToArray();
                    if (fromClient)
                    {
                        this.client = r.RemoteEndPoint;
                        this.fromClient.Enqueue(datagram);
                        await this.back.SendToAsync(datagram, SocketFlags.None, this.server, this.cancellation.Token).ConfigureAwait(false);
                    }
                    else if (this.client is { } client)
                    {
                        await this.front.SendToAsync(datagram, SocketFlags.None, client, this.cancellation.Token).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }
    }
}
