// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections;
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
using Netsphere.Version;
using Tinyhand;
using Xunit;

namespace xUnitTest.NetsphereTest;

[Collection(NetFixtureCollection.Name)]
public class PacketSocketAuditTest
{
    private const int HashOffset = 4; // After the source and destination relay ids.
    private const int TypeOffset = HashOffset + sizeof(uint);
    private const int IdOffset = TypeOffset + sizeof(ushort);

    private readonly NetFixture fixture;

    public PacketSocketAuditTest(NetFixture fixture) => this.fixture = fixture;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResponseToAnyAttemptCompletesARetriedRequest(bool answerLatestAttempt)
    {
        const long EarlierMics = 100_000_000; // The first attempt was sent 100 seconds ago.

        var terminal = this.CreatePacketTerminal();
        terminal.RetransmissionTimeoutMics = long.MaxValue;
        var sender = this.CreateSender();
        var queue = GetField<Queue<NetSender.Item>>(sender, "itemsIpv4");
        var endpoint = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 12345));
        var completion = new TaskCompletionSource<NetResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        PacketTerminal.CreatePacket(42, new PingPacket("late"), out var request);
        var requestOwner = request.Owner!;
        Assert.Equal(NetResult.Success, terminal.SendPacketWithoutRelay(endpoint, request, completion));
        try
        {
            terminal.ProcessSend(sender);
            var item = Assert.Single(PacketTerminalAccess.GetPackets(terminal)).Request!;
            item.GetType().GetProperty("SentMics")!.SetValue(item, Mics.FastSystem - EarlierMics);

            // Exactly one retransmission: the new send time ends the loop.
            terminal.RetransmissionTimeoutMics = 500_000;
            terminal.ProcessSend(sender);
            terminal.RetransmissionTimeoutMics = long.MaxValue;
            Assert.Equal(2, queue.Count);
            Assert.Single(PacketTerminalAccess.GetPackets(terminal));
            Assert.Equal(42ul, BitConverter.ToUInt64(queue.First().MemoryOwner.Span.Slice(IdOffset)));
            var retry = queue.Last().MemoryOwner.Span;
            var retryId = BitConverter.ToUInt64(retry.Slice(IdOffset));
            Assert.NotEqual(42ul, retryId); // Each attempt has its own id, so that a response tells which attempt it answers.
            Assert.Equal((uint)XxHash3.Hash64(retry.Slice(TypeOffset)), BitConverter.ToUInt32(retry.Slice(HashOffset)));

            // Ids that no attempt has used.
            foreach (var unused in new[] { 41ul, retryId + 1, retryId + 5, })
            {
                Assert.Equal(1, ReceivePingResponse(terminal, endpoint, unused));
                Assert.False(completion.Task.IsCompleted);
            }

            // The response to an earlier attempt is as good as the response to the latest one.
            var (answered, other) = answerLatestAttempt ? (retryId, 42ul) : (42ul, retryId);
            Assert.Equal(2, ReceivePingResponse(terminal, endpoint, answered));
            var response = await completion.Task.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
            var responseOwner = response.Received.Owner!;
            response.Return();
            Assert.Equal(NetResult.Success, response.Result);
            Assert.Equal(0, responseOwner.ReferenceCount);
            Assert.Empty(PacketTerminalAccess.GetPackets(terminal));

            // The round-trip time is measured from the attempt that was answered.
            if (answerLatestAttempt)
            {
                Assert.InRange(response.Additional, 0, EarlierMics - 1);
            }
            else
            {
                Assert.True(response.Additional >= EarlierMics, $"The round-trip time was {response.Additional}.");
            }

            // The response to the other attempt arrives after the request has completed.
            Assert.Equal(1, ReceivePingResponse(terminal, endpoint, other));
        }
        finally
        {
            sender.Stop();
            terminal.Stop();
        }

        Assert.Equal(0, requestOwner.ReferenceCount);
    }

    [Fact]
    public async Task HandshakeSucceedsWhenTheRoundTripExceedsTheRetransmissionTimeout()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var packets = terminal.PacketTerminal;
        var (timeoutMics, resendCount) = (packets.RetransmissionTimeoutMics, packets.MaxResendCount);
        using var line = new DelayedLine(new IPEndPoint(IPAddress.Loopback, Alternative.Port), 60);
        var node = new NetNode(new NetAddress(IPAddress.Loopback, line.Port), Alternative.PublicKey);

        // The round trip takes 120 ms or more, so every response arrives after two further attempts have been sent.
        packets.RetransmissionTimeoutMics = 50_000;
        packets.MaxResendCount = 30;
        try
        {
            using var connection = await terminal.Connect(node, Connection.ConnectMode.NoReuse);
            Assert.NotNull(connection);

            // The server has a connection for each attempt; the client uses the one of the attempt that was answered.
            Assert.Equal(2, await connection.GetService<IBasicService>().IncrementInt(1).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        }
        finally
        {
            packets.RetransmissionTimeoutMics = timeoutMics;
            packets.MaxResendCount = resendCount;
        }
    }

    [Fact]
    public void ReceiveLoopEndsWhenTheSocketIsClosedBeforeItStarts()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var type = typeof(NetSocket).GetNestedType("RecvCore", BindingFlags.NonPublic)!;
        var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var core = (ThreadCore)Activator.CreateInstance(type, terminal.ExecutionGroup, new NetSocket(terminal), udp)!; // Its thread is not started.
        try
        {
            // NetSocket.Stop() closes the socket first, possibly before the new thread has executed its first statement.
            udp.Dispose();
            var exception = Record.Exception(() => type.GetMethod("Process", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [core]));
            Assert.Null(exception); // An exception on the receive thread would terminate the process.
        }
        finally
        {
            core.Dispose();
        }
    }

    [Fact]
    public void RepliesAreLimitedAndDoNotDelayRequests()
    {
        var packets = this.CreatePacketTerminal();
        var sender = this.CreateSender();
        var queue = GetField<Queue<NetSender.Item>>(sender, "itemsIpv4");
        var endpoint = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 12345));
        var owners = new List<BytePool.RentedArray>();
        PacketTerminal.CreatePacket(1, new PingPacket("flood"), out var ping);
        try
        {
            // A flood of requests that need no handshake.
            for (var i = 0; i < PacketTerminal.MaxQueuedReplies + 1_000; i++)
            {
                packets.ProcessReceive(endpoint, 0, false, 0, (ushort)PacketType.Ping, ping, Mics.FastSystem);
            }

            var items = PacketTerminalAccess.GetPackets(packets);
            owners.AddRange(items.Select(x => x.MemoryOwner.Owner!));
            Assert.Equal(PacketTerminal.MaxQueuedReplies, items.Length);

            // A further reply is dropped like a lost datagram, and its memory is returned.
            PacketTerminal.CreatePacket(2, new PingPacketResponse(endpoint, "dropped", 0), out var dropped);
            owners.Add(dropped.Owner!);
            Assert.NotEqual(NetResult.Success, packets.SendPacketWithRelay(endpoint, dropped.IncrementAndShare(), false, 0));
            Assert.NotEqual(NetResult.Success, packets.SendPacketWithoutRelay(endpoint, dropped, null));
            Assert.Equal(0, dropped.Owner!.ReferenceCount);

            // A round sends a share of the replies, and keeps capacity for acknowledgements and connections.
            packets.ProcessSend(sender);
            Assert.True(sender.CanSend);
            Assert.Equal(PacketTerminal.ReplyCapacityPerRound, queue.Count);
            Assert.All(queue, x => Assert.Equal((ushort)PacketType.PingResponse, BitConverter.ToUInt16(x.MemoryOwner.Span.Slice(TypeOffset))));
            Assert.Equal(PacketTerminal.MaxQueuedReplies - PacketTerminal.ReplyCapacityPerRound, PacketTerminalAccess.GetPackets(packets).Length);

            // A request and a priority frame of this node are accepted, and they are sent before the waiting replies. The frame does not wait for the request.
            PacketTerminal.CreatePacket(3, new PingPacket("request"), out var request);
            owners.Add(request.Owner!);
            Assert.Equal(NetResult.Success, packets.SendPacketWithoutRelay(endpoint, request, new(TaskCreationOptions.RunContinuationsAsynchronously)));
            PacketTerminal.CreatePacket(4, new PingPacket("frame"), out var frame);
            owners.Add(frame.Owner!);
            Assert.Equal(NetResult.Success, packets.SendPacket(Alternative.NetAddress, frame, null, 0, EndpointResolution.Ipv4, false));

            var sentBefore = queue.Count;
            PrepareRound(sender);
            packets.ProcessSend(sender);
            var sent = queue.Skip(sentBefore).Select(x => (Type: BitConverter.ToUInt16(x.MemoryOwner.Span.Slice(TypeOffset)), Id: BitConverter.ToUInt64(x.MemoryOwner.Span.Slice(IdOffset)))).ToArray();
            Assert.Equal(2 + PacketTerminal.ReplyCapacityPerRound, sent.Length);
            Assert.Equal(((ushort)PacketType.Ping, 4ul), sent[0]);
            Assert.Equal(((ushort)PacketType.Ping, 3ul), sent[1]);
            Assert.All(sent.Skip(2), x => Assert.Equal((ushort)PacketType.PingResponse, x.Type));
        }
        finally
        {
            ping.Return();
            sender.Stop();
            packets.Stop();
        }

        Assert.All(owners, x => Assert.Equal(0, x.ReferenceCount));
    }

    [Fact]
    public async Task PendingHandshakesAreLimited()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var packets = this.CreatePacketTerminal(); // Nothing sends its packets, so the queued responses can be counted.
        var pending = typeof(PacketTerminal).GetField("pendingConnects", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var endpoint = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 12347));
        PacketTerminal.CreatePacket(42, new ConnectPacket(SeedKey.NewEncryption().GetEncryptionPublicKey(), terminal.NodePublicKey.GetHashCode(), default), out var connect);
        try
        {
            // The limit is reached: the handshakes are dropped like lost datagrams, and the client sends them again.
            pending.SetValue(packets, PacketTerminal.MaxPendingConnects);
            for (var i = 0; i < 8; i++)
            {
                packets.ProcessReceive(endpoint, 0, false, 0, (ushort)PacketType.Connect, connect, Mics.FastSystem);
                Assert.Equal(PacketTerminal.MaxPendingConnects, (int)pending.GetValue(packets)!);
            }

            // One handshake fits again. Its work runs on the thread pool, and releases its place afterward.
            pending.SetValue(packets, PacketTerminal.MaxPendingConnects - 1);
            packets.ProcessReceive(endpoint, 0, false, 0, (ushort)PacketType.Connect, connect, Mics.FastSystem);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            while (PacketTerminalAccess.GetPackets(packets).Length == 0 || (int)pending.GetValue(packets)! != PacketTerminal.MaxPendingConnects - 1)
            {
                await Task.Delay(1, timeout.Token);
            }

            var response = Assert.Single(PacketTerminalAccess.GetPackets(packets)).MemoryOwner;
            Assert.Equal((ushort)PacketType.ConnectResponse, BitConverter.ToUInt16(response.Span.Slice(TypeOffset)));
            Assert.Equal(42ul, BitConverter.ToUInt64(response.Span.Slice(IdOffset)));
            Assert.Equal(1, connect.Owner!.ReferenceCount);
        }
        finally
        {
            connect.Return();
            packets.Stop();

            // The accepted handshake created a connection in the terminal of the fixture.
            var connections = GetField<ServerConnection.GoshujinClass>(terminal.ConnectionTerminal, "serverConnections");
            ServerConnection[] created;
            using (connections.LockObject.EnterScope())
            {
                created = connections.Where(x => x.DestinationEndpoint.Equals(endpoint)).ToArray();
            }

            foreach (var x in created)
            {
                terminal.ConnectionTerminal.CloseInternal(x, false);
            }
        }
    }

    [Fact]
    public void PacketsAreCreatedInPacketPoolBuffers()
    {
        PacketTerminal.CreatePacket(1, new PingPacket("size"), out var packet);
        try
        {
            Assert.Equal(PacketPool.MaxPacketSize, packet.Owner!.Array.Length);
        }
        finally
        {
            packet.Return();
        }
    }

    [Fact]
    public void PacketLargerThanThePoolBufferIsCreatedAndRejected()
    {
        var packets = this.CreatePacketTerminal();
        var endpoint = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 12345));
        var signature = new byte[3_000];
        Array.Fill(signature, (byte)1);
        try
        {
            // The packet does not fit into the buffer of the pool, so the writer continues in other memory.
            PacketTerminal.CreatePacket(1, new GetVersionResponse(new CertificateToken<VersionInfo>(new()) { Signature = signature, }), out var large);
            var owner = large.Owner!;
            Assert.True(large.Length > PacketPool.MaxPacketSize);
            Assert.Equal((ushort)PacketType.GetVersionResponse, BitConverter.ToUInt16(large.Span.Slice(TypeOffset)));
            Assert.Equal(1ul, BitConverter.ToUInt64(large.Span.Slice(IdOffset)));
            Assert.Equal((uint)XxHash3.Hash64(large.Span.Slice(TypeOffset)), BitConverter.ToUInt32(large.Span.Slice(HashOffset)));
            Assert.Equal(signature, TinyhandSerializer.DeserializeObject<GetVersionResponse>(large.Span.Slice(PacketHeader.Length))!.Token!.Signature);

            // It does not fit into a datagram either.
            Assert.Equal(NetResult.InvalidData, packets.SendPacketWithRelay(endpoint, large.IncrementAndShare(), false, 0));
            Assert.Equal(NetResult.InvalidData, packets.SendPacketWithoutRelay(endpoint, large.IncrementAndShare(), default));
            Assert.Equal(NetResult.InvalidData, packets.SendPacket(Alternative.NetAddress, large, default, 0, EndpointResolution.Ipv4, false));
            Assert.Equal(0, owner.ReferenceCount);
            Assert.Empty(PacketTerminalAccess.GetPackets(packets));
        }
        finally
        {
            packets.Stop();
        }
    }

    [Fact]
    public void PacketPoolServesTheLargestDefaultBlock()
    {
        var count = new ConnectionAgreement().MaxBlockGenes; // 3,361 packets for 4 MB; a sender and a receiver hold all of them at once.
        Assert.True(count > 3_000);
        var list = new List<BytePool.RentedArray>(count);
        try
        {
            for (var i = 0; i < count; i++)
            {
                list.Add(PacketPool.Rent());
            }

            foreach (var x in list)
            {
                x.Return();
            }

            list.Clear(); // The pool is warm.
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < count; i++)
            {
                list.Add(PacketPool.Rent());
            }

            allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
            Assert.True(allocated < 1_000_000, $"A second block of {count} packets allocated {allocated} bytes.");
        }
        finally
        {
            foreach (var x in list)
            {
                x.Return();
            }
        }
    }

    [Fact]
    public void SocketAddressCacheKeepsHundredsOfPeers()
    {
        const int Count = 256;

        var cache = new SocketAddressCache();
        var endPoints = Enumerable.Range(0, Count).Select(i => new IPEndPoint(new IPAddress(new byte[] { 10, 0, (byte)(i >> 8), (byte)i, }), 10_000 + i)).ToArray();
        var addresses = endPoints.Select(cache.GetSocketAddress).ToArray();

        // A peer that shares its entry with another peer is converted again, which allocates.
        var hits = 0;
        for (var i = 0; i < Count; i++)
        {
            if (ReferenceEquals(addresses[i], cache.GetSocketAddress(endPoints[i])))
            {
                hits++;
            }
        }

        Assert.True(hits >= Count * 8 / 10, $"Only {hits} of {Count} peers were kept.");
    }

    [Fact]
    public void RequestsFromTheOutgoingCircuitAreNotAnswered()
    {
        var terminal = this.CreatePacketTerminal();
        var endpoint = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 12345));
        PacketTerminal.CreatePacket(42, new PingPacket("circuit"), out var ping);
        try
        {
            // The outgoing circuit carries the requests of this node; a request that arrives through it is not served.
            terminal.ProcessReceive(endpoint, 1, false, 0, (ushort)PacketType.Ping, ping, Mics.FastSystem);
            Assert.Empty(PacketTerminalAccess.GetPackets(terminal));
            Assert.Equal(1, ping.Owner!.ReferenceCount);

            // The same request without a relay is answered.
            terminal.ProcessReceive(endpoint, 0, false, 0, (ushort)PacketType.Ping, ping, Mics.FastSystem);
            var response = Assert.Single(PacketTerminalAccess.GetPackets(terminal)).MemoryOwner;
            Assert.Equal((ushort)PacketType.PingResponse, BitConverter.ToUInt16(response.Span.Slice(TypeOffset)));
            Assert.Equal(42ul, BitConverter.ToUInt64(response.Span.Slice(IdOffset)));
            Assert.Equal(1, ping.Owner!.ReferenceCount);
        }
        finally
        {
            ping.Return();
            terminal.Stop();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PunchFromTheIncomingCircuitIsNotAnswered(bool relayed)
    {// The answer goes directly to an endpoint that the sender chooses, which would reveal the address that the circuit hides.
        var terminal = this.CreatePacketTerminal();
        var endpoint = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 12345));
        var destination = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 12346));
        var relay = relayed ? new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 12347)) : default;
        PacketTerminal.CreatePacket(42, new PunchPacket(relay, destination), out var punch);
        try
        {
            terminal.ProcessReceive(endpoint, 1, true, 0, (ushort)PacketType.Punch, punch, Mics.FastSystem);
            Assert.Empty(PacketTerminalAccess.GetPackets(terminal));

            // Without a circuit, it is answered as before.
            terminal.ProcessReceive(endpoint, 0, false, 0, (ushort)PacketType.Punch, punch, Mics.FastSystem);
            Assert.Equal((relayed ? relay : destination).EndPoint, Assert.Single(PacketTerminalAccess.GetPackets(terminal)).EndPoint);
        }
        finally
        {
            punch.Return();
            terminal.Stop();
        }
    }

    [Fact]
    public void ResponseAfterACompletedWaitReturnsItsMemory()
    {
        var terminal = this.CreatePacketTerminal();
        var endpoint = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 12345));
        var completion = new TaskCompletionSource<NetResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        PacketTerminal.CreatePacket(42, new PingPacket("late"), out var request);
        var requestOwner = request.Owner!;
        Assert.Equal(NetResult.Success, terminal.SendPacketWithoutRelay(endpoint, request, completion));
        try
        {
            // The waiting side has given up, but its packet is still registered.
            Assert.True(completion.TrySetCanceled(TestContext.Current.CancellationToken));
            Assert.Equal(1, ReceivePingResponse(terminal, endpoint, 42));
            Assert.Empty(PacketTerminalAccess.GetPackets(terminal));
            Assert.Equal(0, requestOwner.ReferenceCount);
        }
        finally
        {
            terminal.Stop();
        }
    }

    [Fact]
    public async Task FailedBindLeavesTheSocketStoppedAndRestartable()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var socket = new NetSocket(terminal);
        using var blocker = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ExclusiveAddressUse = true, }; // Rejects a second socket on its port, also one that allows the reuse of addresses.
        blocker.Bind(new IPEndPoint(IPAddress.Any, 0));
        var port = ((IPEndPoint)blocker.LocalEndPoint!).Port;
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            Assert.False(socket.Start(terminal.ExecutionGroup, port, false, out var boundPort));
            Assert.Equal(0, boundPort);
            Assert.Null(socket.UnsafeUdpClient);

            // The failed start left nothing behind: the socket starts on another port, and receives.
            Assert.True(socket.Start(terminal.ExecutionGroup, 0, false, out boundPort));
            Assert.NotEqual(0, boundPort);
            Assert.NotEqual(port, boundPort);
            byte[] bytes = [1, 2, 3];
            await client.SendAsync(bytes, new IPEndPoint(IPAddress.Loopback, boundPort), timeout.Token);
            Assert.Equal(bytes, (await client.ReceiveAsync(timeout.Token)).Buffer); // Short datagrams are returned as health checks.
        }
        finally
        {
            socket.Stop();
        }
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

    private static T GetField<T>(object instance, string name)
        => (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

    private static void PrepareRound(NetSender sender)
        => typeof(NetSender).GetMethod("Prepare", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sender, null); // A new round with the full capacity.

    private PacketTerminal CreatePacketTerminal()
        => new(this.fixture.NetUnit.NetBase, this.fixture.NetUnit.NetTerminal, this.fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>().RootLogService.GetLogger<PacketTerminal>());

    private NetSender CreateSender()
    {// The sender is not started: the packets stay in its queues until Stop() returns them.
        var sender = new NetSender(this.fixture.NetUnit.NetTerminal, this.fixture.NetUnit.NetBase, this.fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>().RootLogService.GetLogger<NetSender>());
        PrepareRound(sender);
        return sender;
    }

    private sealed class DelayedLine : IDisposable
    {// Forwards the datagrams between a client and a server after a delay.
        private readonly CancellationTokenSource cancellation = new();
        private readonly Socket front = CreateSocket();
        private readonly Socket back = CreateSocket();
        private readonly EndPoint server;
        private readonly int delayMilliseconds;
        private volatile EndPoint? client;

        public DelayedLine(EndPoint server, int delayMilliseconds)
        {
            this.server = server;
            this.delayMilliseconds = delayMilliseconds;
            _ = this.Forward(this.front, true);
            _ = this.Forward(this.back, false);
        }

        public ushort Port
            => (ushort)((IPEndPoint)this.front.LocalEndPoint!).Port;

        public void Dispose()
        {
            this.cancellation.Cancel();
            this.front.Dispose();
            this.back.Dispose();
        }

        private static Socket CreateSocket()
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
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
                    var r = await source.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), this.cancellation.Token);
                    if (fromClient)
                    {
                        this.client = r.RemoteEndPoint;
                    }

                    _ = this.Deliver(buffer.AsSpan(0, r.ReceivedBytes).ToArray(), fromClient);
                }
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }

        private async Task Deliver(byte[] data, bool fromClient)
        {
            try
            {
                await Task.Delay(this.delayMilliseconds, this.cancellation.Token);
                await (fromClient ? this.back : this.front).SendToAsync(data, SocketFlags.None, fromClient ? this.server : this.client!, this.cancellation.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }
    }
}
