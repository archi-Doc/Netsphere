// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Netsphere.Core;
using Netsphere.Relay;
using Tinyhand.IO;

namespace Netsphere.Packet;

/// <summary>
/// Exchanges single datagrams with other nodes without a connection, for example to ping a node.
/// </summary>
/// <remarks>The datagrams are not encrypted. Use a <see cref="ClientConnection"/> for application data.</remarks>
public sealed partial class PacketTerminal
{
    [ValueLinkObject(Isolation = IsolationLevel.Serializable)]
    private sealed partial class Item
    {
        // A request of this node: WaitingToSend -> WaitingForResponse -> Complete or Resend
        // Packets without a response do not need an item, see frames and replies.
        [Link(Type = ChainType.LinkedList, Name = "WaitingToSendList", AutoLink = true)]
        [Link(Type = ChainType.LinkedList, Name = "WaitingForResponseList", AutoLink = false)]
        public Item(IPEndPoint endPoint, ulong packetId, BytePool.RentedMemory dataToBeMoved, TaskCompletionSource<NetResponse> responseTcs, ushort expectedResponseType, NetEndpoint? responseEndpoint)
        {
            if (dataToBeMoved.Span.Length < PacketHeader.Length)
            {
                throw new InvalidOperationException();
            }

            this.EndPoint = endPoint;
            this.PacketId = packetId;
            this.MemoryOwner = dataToBeMoved;
            this.ResponseTcs = responseTcs;
            this.ExpectedResponseType = expectedResponseType;
            this.ResponseEndpoint = responseEndpoint;
        }

        [Link(Primary = true, Type = ChainType.Unordered, GenerateValue = true)]
        public ulong PacketId { get; set; }

        public IPEndPoint EndPoint { get; }

        public BytePool.RentedMemory MemoryOwner { get; private set; }

        public ushort ExpectedResponseType { get; }

        public NetEndpoint? ResponseEndpoint { get; }

        public TaskCompletionSource<NetResponse> ResponseTcs { get; }

        public long SentMics { get; set; }

        public long FirstSentMics { get; set; } // The send time of the first attempt, if the request was sent again with the same id.

        public int ResentCount { get; set; }

        public List<long>? EarlierSentMics { get; set; } // The send times of the attempts before the latest one, if each attempt has its own id (PacketId + attempt number).

        public bool IsAttemptUnknown // The request was sent again with the same id, so a response does not tell which attempt it answers.
            => this.ResentCount > 0 && this.EarlierSentMics is null;

        public void PreparePacketForRetry()
        {
            if (this.MemoryOwner.Owner?.ReferenceCount == 1)
            {// The previous datagram has already left the send queue; the item owns the only lease.
                return;
            }

            var copy = BytePool.Default.Rent(this.MemoryOwner.Length).AsMemory(0, this.MemoryOwner.Length);
            this.MemoryOwner.Span.CopyTo(copy.Span);
            this.MemoryOwner.Return();
            this.MemoryOwner = copy;
        }

        public void Remove()
        {
            this.MemoryOwner.Return();
            this.Goshujin = null;
        }
    }

    private readonly struct PendingConnect : IDisposable
    {// Releases the place of a handshake in pendingConnects when its work ends.
        public PendingConnect(PacketTerminal packetTerminal)
        {
            this.packetTerminal = packetTerminal;
        }

        public void Dispose()
            => Interlocked.Decrement(ref this.packetTerminal.pendingConnects);

        private readonly PacketTerminal packetTerminal;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="PacketTerminal"/> class. <see cref="NetTerminal"/> creates it.
    /// </summary>
    /// <param name="netBase">The options and keys of this node.</param>
    /// <param name="netTerminal">The owner.</param>
    /// <param name="logger">The logger.</param>
    public PacketTerminal(NetBase netBase, NetTerminal netTerminal, ILogger<PacketTerminal> logger)
    {
        this.netBase = netBase;
        this.netTerminal = netTerminal;
        this.logger = logger;

        this.RetransmissionTimeoutMics = NetConstants.DefaultRetransmissionTimeoutMics;
        this.MaxResendCount = 3; // The last attempt leaves one interval before NetTerminal.PacketTransmissionTimeout ends the wait.
    }

    /// <summary>
    /// Gets or sets the time in microseconds after which a packet without a response is sent again.
    /// </summary>
    public long RetransmissionTimeoutMics { get; set; }

    /// <summary>
    /// Gets or sets how many times a packet without a response is sent again.
    /// </summary>
    public int MaxResendCount { get; set; }

    internal const int UnknownRttMics = -1; // Reported to the handshake instead of a round-trip time that cannot be attributed to one attempt.
    internal const int MaxQueuedFrames = 5_000; // Frames of the connections that may wait for sending (200 ms of their share). Further frames are dropped like lost datagrams.
    internal const int FrameDestinationShare = 16; // A destination may use this fraction of the free space of the frame queue, so that the frames of one peer cannot fill it.
    internal const int FrameDestinationSlots = 1 << 10; // Destinations are counted by their hash. Two destinations that share a slot share its limit.
    internal const int FrameCapacityPerRound = NetConstants.SendCapacityPerRound / 2; // A peer decides how many frames are sent to it (a response to every knock, an acknowledgement of every small block), so they must not use the whole round.
    internal const int MaxQueuedReplies = 5_000; // Replies to other nodes that may wait for sending (about 200 ms of their share). Further replies are dropped like lost datagrams.
    internal const int ReplyCapacityPerRound = NetConstants.SendCapacityPerRound / 2; // The rest of a round stays available for acknowledgements and connections.
    internal const int ReservedCapacityPerRound = NetConstants.SendCapacityPerRound / 5; // Frames and replies together leave this part of a round to the acknowledgements and the genes of the connections.
    internal static readonly int MaxPendingConnects = Math.Max(64, 16 * Environment.ProcessorCount); // Handshakes that may wait for the thread pool.

    private readonly NetBase netBase;
    private readonly NetTerminal netTerminal;
    private readonly ILogger logger;
    private readonly Item.GoshujinClass items = new(); // Requests of this node
    private readonly Queue<NetSender.Item> frames = new(); // Frames of the connections (Ack, Close, Knock). Guarded by items.LockObject.
    private readonly Queue<ushort> frameDestinations = new(); // The destination slot of each queued frame, in the same order. Guarded by items.LockObject.
    private readonly ushort[] queuedFramesPerDestination = new ushort[FrameDestinationSlots]; // The number of queued frames for each destination slot. Guarded by items.LockObject.
    private readonly Queue<NetSender.Item> replies = new(); // Replies to the requests of other nodes. Guarded by items.LockObject.
    private long queuedFrames; // The number of frames that have entered the queue so far. Guarded by items.LockObject.
    private long sentFrames; // The number of frames that have left the queue so far. Guarded by items.LockObject.
    private bool stopped;
    private int maxRetryIds; // An upper bound of the number of retry ids that a pending request has used. Guarded by items.LockObject.
    private int pendingConnects; // Handshakes that wait for the thread pool or run on it.

    /// <summary>
    /// Creates a datagram from a packet, for example in the function set by <see cref="NetBase.SetRespondPacketFunc"/>.
    /// </summary>
    /// <typeparam name="TPacket">The type of the packet.</typeparam>
    /// <param name="packetId">The packet id. A response has the id of its request.</param>
    /// <param name="packet">The packet.</param>
    /// <param name="rentMemory">The datagram, which the receiver of this value must return.</param>
    /// <exception cref="InvalidOperationException">The packet does not fit into a datagram.</exception>
    public static void CreatePacket<TPacket>(ulong packetId, TPacket packet, out BytePool.RentedMemory rentMemory)
        where TPacket : IPacket, ITinyhandSerializable<TPacket>
    {
        if (packetId == 0)
        {
            packetId = RandomVault.Default.NextUInt64();
        }

        var writer = new TinyhandWriter(PacketPool.Rent()); // A packet that can be sent fits into this buffer. The writer continues in other pooled memory if it does not.

        // PacketHeaderCode
        scoped Span<byte> header = stackalloc byte[PacketHeader.Length];
        var span = header;

        BitConverter.TryWriteBytes(span, (RelayId)0); // SourceRelayId
        span = span.Slice(sizeof(RelayId));
        BitConverter.TryWriteBytes(span, (RelayId)0); // DestinationRelayId
        span = span.Slice(sizeof(RelayId));

        BitConverter.TryWriteBytes(span, 0u); // Hash
        span = span.Slice(sizeof(uint));

        BitConverter.TryWriteBytes(span, (ushort)TPacket.PacketType); // PacketType
        span = span.Slice(sizeof(ushort));

        BitConverter.TryWriteBytes(span, packetId); // Id

        try
        {
            writer.WriteRaw(header);
            TinyhandSerializer.SerializeObject(ref writer, packet);
            rentMemory = writer.FlushAndGetRentMemory();
        }
        finally
        {
            writer.Dispose();
        }

        // Get checksum
        span = rentMemory.Span;
        BitConverter.TryWriteBytes(span.Slice(RelayHeader.RelayIdLength), (uint)XxHash3.Hash64(span.Slice(RelayHeader.RelayIdLength + sizeof(uint))));
    }

    /// <summary>
    /// Sends a packet to a specified address and waits for a response.
    /// </summary>
    /// <typeparam name="TSend">The type of the packet to send. Must implement IPacket and ITinyhandSerializable.</typeparam>
    /// <typeparam name="TReceive">The type of the packet to receive. Must implement IPacket and ITinyhandSerializable.</typeparam>
    /// <param name="netAddress">The address to send the packet to.</param>
    /// <param name="packet">The packet to send.</param>
    /// <param name="relayNumber">Specify the minimum number of relays or the target relay [default is 0].<br/>
    /// relayNumber &lt; 0: The target relay.<br/>
    /// relayNumber == 0: Relays are not necessary.<br/>
    /// relayNumber &gt; 0: The minimum number of relays.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <param name="endpointResolution">The endpoint resolution strategy.</param>
    /// <param name="incomingCircuit">true if the incoming circuit is used; otherwise, false.</param>
    /// <returns>A task that represents the asynchronous operation. The task result contains the <see cref="NetResult"/>, the received packet value of type <typeparamref name="TReceive"/>, and the round-trip time in microseconds.<br/>
    /// A request through a relay circuit or to a relay id keeps its packet id when it is sent again, so its response does not tell which attempt it answers. If such a request was sent again, the time since the first attempt is reported: it can be longer than the round trip, but it is never shorter.</returns>
    public Task<(NetResult Result, TReceive? Value, int RttMics)> SendAndReceive<TSend, TReceive>(NetAddress netAddress, TSend packet, int relayNumber = 0, CancellationToken cancellationToken = default, EndpointResolution endpointResolution = EndpointResolution.PreferIpv6, bool incomingCircuit = false)
        where TSend : IPacket, ITinyhandSerializable<TSend>
        where TReceive : IPacket, ITinyhandSerializable<TReceive>
        => this.SendAndReceiveCore<TSend, TReceive>(netAddress, packet, relayNumber, cancellationToken, endpointResolution, incomingCircuit, false);

    internal static bool TrySelectAddressFamily(ref NetAddress netAddress, bool ipv4)
    {// Keeps the IPv4 or the IPv6 address only. The result is the address of the endpoint that TryCreateIpv4() or TryCreateIpv6() creates, without creating it.
        if (ipv4 ? !netAddress.IsValidIpv4 : !netAddress.IsValidIpv6)
        {
            return false;
        }

        netAddress = ipv4
            ? new NetAddress(netAddress.RelayId, netAddress.Address4, 0, 0, netAddress.Port)
            : new NetAddress(netAddress.RelayId, 0, netAddress.Address6A, netAddress.Address6B, netAddress.Port);
        return true;
    }

    internal static int GetFrameDestination(IPEndPoint endPoint, RelayId relayId)
        => endPoint.GetHashCode() ^ relayId; // The hash of the peer that receives a frame: its address and port, and the relay id if it is reached behind a relay.

    internal static int GetFrameDestination(NetAddress address)
        => HashCode.Combine(address.Address4, address.Address6A, address.Address6B, address.Port, address.RelayId); // Through a circuit, the datagrams of all connections go to the first relay, so the peer is the address behind it.

    internal async Task<(NetResult Result, TReceive? Value, int RttMics)> SendAndReceiveCore<TSend, TReceive>(NetAddress netAddress, TSend packet, int relayNumber, CancellationToken cancellationToken, EndpointResolution endpointResolution, bool incomingCircuit, bool reportUnknownRtt)
        where TSend : IPacket, ITinyhandSerializable<TSend>
        where TReceive : IPacket, ITinyhandSerializable<TReceive>
    {// reportUnknownRtt: if the request was sent again with the same packet id, RttMics is UnknownRttMics instead of the time since the first attempt. The handshake asks for it, because such a time must not become the first sample of a connection.
        if (!this.netTerminal.IsActive)
        {
            return (NetResult.Closed, default, 0);
        }

        var responseTcs = new TaskCompletionSource<NetResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        CreatePacket(0, packet, out var rentMemory); // CreatePacketCode
        var result = this.SendPacket(netAddress, rentMemory, responseTcs, relayNumber, endpointResolution, incomingCircuit, out var item);
        if (result != NetResult.Success || item is null)
        {
            return (result, default, 0);
        }

        if (NetConstants.LogLowLevelNet)
        {
            // this.logger.GetWriter(LogLevel.Debug)?.Write($"{this.netTerminal.NetTerminalString} to {endPoint.ToString()} {rentMemory.Length} {typeof(TSend).Name}/{typeof(TReceive).Name}");
        }

        var responseTaken = false;
        try
        {
            var response = await this.netTerminal.Wait(responseTcs.Task, this.netTerminal.PacketTransmissionTimeout, cancellationToken).ConfigureAwait(false);
            responseTaken = responseTcs.Task.IsCompletedSuccessfully && response.Equals(responseTcs.Task.Result);

            if (response.IsFailure)
            {
                response.Return();
                return new(response.Result, default, 0);
            }

            TReceive? receive;
            try
            {
                receive = TinyhandSerializer.DeserializeObject<TReceive>(response.Received.Span.Slice(PacketHeader.Length));
            }
            catch
            {
                return new(NetResult.DeserializationFailed, default, 0);
            }
            finally
            {
                response.Return();
            }

            // The response has removed the item from the terminal, so its state does not change anymore.
            return (NetResult.Success, receive, reportUnknownRtt && item.IsAttemptUnknown ? UnknownRttMics : (int)response.Additional);
        }
        catch (OperationCanceledException)
        {
            return (NetResult.Canceled, default, 0);
        }
        catch
        {
            return (NetResult.Timeout, default, 0);
        }
        finally
        {
            if (!responseTaken && !responseTcs.TrySetCanceled() && responseTcs.Task.IsCompletedSuccessfully)
            {
                responseTcs.Task.Result.Return();
            }

            using (this.items.LockObject.EnterScope())
            {
                if (item.Goshujin == this.items)
                {// Still pending (no response, not timed out): release the queued packet.
                    item.Remove();
                }
            }
        }
    }

    /*/// <summary>
    /// Sends a packet to a specified address and waits for a response.
    /// </summary>
    /// <typeparam name="TSend">The type of the packet to send. Must implement IPacket and ITinyhandSerializable.</typeparam>
    /// <typeparam name="TReceive">The type of the packet to receive. Must implement IPacket and ITinyhandSerializable.</typeparam>
    /// <param name="endPoint">The endpoint to send the packet to.</param>
    /// <param name="packet">The packet to send.</param>
    /// <param name="relayNumber">Specify the minimum number of relays or the target relay [default is 0].<br/>
    /// &lt; 0: The target relay.<br/>
    /// 0: Relays are not necessary.<br/>
    /// 0 &gt;: The minimum number of relays.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public async Task<(NetResult Result, TReceive? Value, int RttMics)> SendAndReceive<TSend, TReceive>(NetEndpoint endPoint, TSend packet, int relayNumber = 0)
    where TSend : IPacket, ITinyhandSerializable<TSend>
    where TReceive : IPacket, ITinyhandSerializable<TReceive>
    {
        if (!this.netTerminal.IsActive)
        {
            return (NetResult.Closed, default, 0);
        }

        var responseTcs = new TaskCompletionSource<NetResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        CreatePacket(0, packet, out var rentMemory);
        this.AddSendPacket(endPoint, rentMemory, responseTcs);

        if (NetConstants.LogLowLevelNet)
        {
            // this.logger.GetWriter(LogLevel.Debug)?.Write($"{this.netTerminal.NetTerminalString} to {endPoint.ToString()} {rentMemory.Length} {typeof(TSend).Name}/{typeof(TReceive).Name}");
        }

        try
        {
            var response = await this.netTerminal.Wait(responseTcs.Task, this.netTerminal.PacketTransmissionTimeout, default).ConfigureAwait(false);

            if (response.IsFailure)
            {
                return new(response.Result, default, 0);
            }

            TReceive? receive;
            try
            {
                receive = TinyhandSerializer.DeserializeObject<TReceive>(response.Received.Span.Slice(PacketHeader.Length));
            }
            catch
            {
                return new(NetResult.DeserializationFailed, default, 0);
            }
            finally
            {
                response.Return();
            }

            return (NetResult.Success, receive, (int)response.Additional);
        }
        catch
        {
            return (NetResult.Timeout, default, 0);
        }
    }*/

    /// <summary>
    /// Gets the number of the frame that was queued last. The frames are sent in this order.
    /// </summary>
    internal long LastFrameNumber => Volatile.Read(ref this.queuedFrames);

    /// <summary>
    /// Determines whether a frame has left the queue.
    /// </summary>
    /// <param name="frameNumber">The number of the frame (<see cref="LastFrameNumber"/>). 0 stands for no frame.</param>
    /// <returns><see langword="true"/> if the frame and the frames before it have been sent.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsFrameSent(long frameNumber)
        => Volatile.Read(ref this.sentFrames) >= frameNumber;

    internal void ProcessSend(NetSender netSender)
    {
        using (this.items.LockObject.EnterScope())
        {
            if (this.maxRetryIds != 0 && this.items.WaitingForResponseListChain.Count == 0)
            {// No request waits for a response, so no response to an earlier attempt can match.
                this.maxRetryIds = 0;
            }

            // The frames of the connections are sent first, but they use a part of the round only: a peer that makes this node send frames must not take the capacity of everything else.
            for (var i = 0; i < FrameCapacityPerRound && this.frames.Count > 0; i++)
            {
                if (!netSender.CanSend)
                {
                    return;
                }

                var frame = this.frames.Dequeue();
                this.queuedFramesPerDestination[this.frameDestinations.Dequeue()]--;
                Volatile.Write(ref this.sentFrames, this.sentFrames + 1);
                netSender.Send_NotThreadSafe(frame.EndPoint, frame.MemoryOwner); // Moved
            }

            while (this.items.WaitingToSendListChain.First is { } item)
            {// Waiting to send
                if (!netSender.CanSend)
                {
                    return;
                }

                if (NetConstants.LogLowLevelNet)
                {
                    // this.logger.GetWriter(LogLevel.Debug)?.Write($"{this.netTerminal.NetTerminalString} to {item.EndPoint.ToString()}, Send packet id:{item.PacketId}");
                }

                // WaitingToSend -> WaitingForResponse
                netSender.Send_NotThreadSafe(item.EndPoint, item.MemoryOwner.IncrementAndShare());
                item.SentMics = Mics.FastSystem;
                this.items.WaitingToSendListChain.Remove(item);
                this.items.WaitingForResponseListChain.AddLast(item);
            }

            while (this.items.WaitingForResponseListChain.First is { } item && (Mics.FastSystem - item.SentMics) > this.RetransmissionTimeoutMics)
            {// Waiting for response list
                if (!netSender.CanSend)
                {
                    return;
                }

                if (item.ResentCount >= this.MaxResendCount)
                {// The maximum number of resend attempts reached.
                    item.Remove();
                    item.ResponseTcs.TrySetResult(new(NetResult.Timeout));
                    continue;
                }

                // PacketHeaderCode
                if (MemoryMarshal.Read<RelayId>(item.MemoryOwner.Span.Slice(sizeof(RelayId))) == 0)
                {// No relay
                    // The previous attempt may still be queued by NetSender.
                    item.PreparePacketForRetry();
                    var span = item.MemoryOwner.Span;
                    // Reset packet id in order to improve the accuracy of RTT measurement.
                    // Each attempt uses the next id, and the item keeps the first one: a response to any attempt finds the item, and its id tells which attempt it answers.
                    var earlierSentMics = item.EarlierSentMics ??= new(2);
                    earlierSentMics.Add(item.SentMics);
                    var newPacketId = item.PacketId + (ulong)earlierSentMics.Count;
                    if (this.maxRetryIds < earlierSentMics.Count)
                    {
                        this.maxRetryIds = earlierSentMics.Count;
                    }

                    BitConverter.TryWriteBytes(span.Slice(RelayHeader.RelayIdLength + 6), newPacketId);
                    BitConverter.TryWriteBytes(span.Slice(RelayHeader.RelayIdLength), (uint)XxHash3.Hash64(span.Slice(RelayHeader.RelayIdLength + 4)));
                }
                else if (item.ResentCount == 0)
                {// The same datagram is sent again (its id is inside the relay encryption, or it is addressed to a relay id), so a response will not tell which attempt it answers.
                    // Keep the time of the first attempt: measured from it, the round-trip time is never too short.
                    item.FirstSentMics = item.SentMics;
                }

                netSender.Send_NotThreadSafe(item.EndPoint, item.MemoryOwner.IncrementAndShare());
                item.SentMics = Mics.FastSystem;
                item.ResentCount++;
                this.items.WaitingForResponseListChain.AddLast(item);
            }

            // Replies to other nodes are sent last and use a part of the round only, so that a flood of requests cannot take the capacity of the acknowledgements and the connections.
            // The frames above have their own part. The replies stop where both parts together would use the reserved capacity.
            var replyLimit = netSender.SendCapacity - ReservedCapacityPerRound;
            for (var i = 0; i < ReplyCapacityPerRound && netSender.SendCount < replyLimit && this.replies.TryDequeue(out var reply); i++)
            {
                netSender.Send_NotThreadSafe(reply.EndPoint, reply.MemoryOwner); // Moved
            }
        }
    }

    internal void ProcessReceive(NetEndpoint endpoint, int relayNumber, bool incomingRelay, RelayId destinationRelayId, ushort packetUInt16, BytePool.RentedMemory toBeShared, long currentSystemMics)
    {// Checked: toBeShared.Length
        if (toBeShared.Length < PacketHeader.Length || toBeShared.Length > NetConstants.MaxPacketLength)
        {
            return;
        }

        if (NetConstants.LogLowLevelNet)
        {
            // this.logger.GetWriter(LogLevel.Debug)?.Write($"Receive actual");
        }

        // PacketHeaderCode
        var span = toBeShared.Span;
        if (BitConverter.ToUInt32(span.Slice(RelayHeader.RelayIdLength)) != (uint)XxHash3.Hash64(span.Slice(RelayHeader.RelayIdLength + sizeof(uint))))
        {// Checksum
            return;
        }

        var packetType = (PacketType)packetUInt16;
        var packetId = BitConverter.ToUInt64(span.Slice(RelayHeader.RelayIdLength + sizeof(uint) + sizeof(PacketType)));

        span = span.Slice(PacketHeader.Length);
        if (packetUInt16 < 128)
        {// Packet types (0-127), Client -> Server
            if (relayNumber != 0 && !incomingRelay)
            {// Outgoing relay
                return;
            }

            if (packetType == PacketType.Connect)
            {// ConnectPacket
                if (!this.netTerminal.IsActive)
                {
                    return;
                }
                else if (!this.netBase.NetOptions.EnableServer)
                {
                    return;
                }

                if (TinyhandSerializer.TryDeserialize<ConnectPacket>(span, out var p))
                {
                    if (p.ServerPublicKeyChecksum != this.netTerminal.NodePublicKey.GetHashCode())
                    {// Public Key does not match
                        return;
                    }

                    this.QueueConnectResponse(endpoint, p, packetId, incomingRelay, relayNumber);

                    return;
                }
            }
            else if (packetType == PacketType.Ping)
            {// PingPacket
                var netOptions = this.netBase.NetOptions;
                if (netOptions.EnablePing ||
                    endpoint.IsPrivateOrLocalLoopbackAddress())
                {
                    var packet = new PingPacketResponse(endpoint, netOptions.NodeName, netOptions.NetsphereId);
                    CreatePacket(packetId, packet, out var rentMemory); // CreatePacketCode (no relay)
                    // this.SendPacketWithoutRelay(endpoint, rentMemory, default);
                    this.SendPacketWithRelay(endpoint, rentMemory, incomingRelay, relayNumber);

                    if (NetConstants.LogLowLevelNet)
                    {
                        // this.logger.GetWriter()?.Write($"{this.netTerminal.NetTerminalString} to {endPoint.ToString()} PingResponse");
                    }
                }

                return;
            }
            else if (packetType == PacketType.Punch)
            {// PunchPacket
                if (relayNumber != 0)
                {// The response goes directly to the endpoint in the packet. It would reveal the address that the incoming circuit hides.
                    return;
                }

                var netOptions = this.netBase.NetOptions;
                if (netOptions.EnablePing)
                {
                    if (TinyhandSerializer.TryDeserialize<PunchPacket>(span, out var p) &&
                        p.DestinationEndpoint.IsValid)
                    {
                        // Console.WriteLine($"PunchPacket {p.ToString()}");
                        if (p.RelayEndpoint.IsValid)
                        {// Relay
                            var packet = new PunchPacket(default, p.DestinationEndpoint);
                            CreatePacket(packetId, packet, out var rentMemory); // CreatePacketCode (no relay)
                            this.SendPacketWithoutRelay(p.RelayEndpoint, rentMemory, default);
                        }
                        else
                        {// Response
                            var packet = new PunchPacketResponse();
                            CreatePacket(packetId, packet, out var rentMemory); // CreatePacketCode (no relay)
                            this.SendPacketWithoutRelay(p.DestinationEndpoint, rentMemory, default);
                        }
                    }
                }

                return;
            }
            else if (packetType == PacketType.GetInformation)
            {// GetInformationPacket
                if (this.netBase.AllowUnsafeConnection)
                {
                    var packet = new GetInformationPacketResponse(this.netTerminal.NodePublicKey, this.netTerminal.NetStats.OwnNetNode);
                    CreatePacket(packetId, packet, out var rentMemory); // CreatePacketCode (no relay)
                    // this.SendPacketWithoutRelay(endpoint, rentMemory, default);
                    this.SendPacketWithRelay(endpoint, rentMemory, incomingRelay, relayNumber);
                }

                return;
            }
            else if (packetType == PacketType.PingRelay)
            {// PingRelay
                var packet = this.netTerminal.RelayAgent.ProcessPingRelay(destinationRelayId);
                if (packet is not null)
                {
                    // Console.WriteLine($"{relayNumber} {packet.ToString()} -> {endpoint}");
                    CreatePacket(packetId, packet, out var rentMemory);
                    // this.SendPacketWithoutRelay(endpoint, rentMemory, default);
                    this.SendPacketWithRelay(endpoint, rentMemory, incomingRelay, relayNumber);
                }

                return;
            }
            else if (NetConstants.EnableOpenSesami &&
                packetType == PacketType.OpenSesami &&
                relayNumber > 0 && incomingRelay)
            {
                if (TinyhandSerializer.TryDeserialize<OpenSesamiPacket>(span, out var p))
                {
                    OpenSesamiResponse packet;
                    if (this.netTerminal.IncomingCircuit.AllowOpenSesami &&
                        this.netTerminal.NetStats.OwnNetNode is { } ownNetNode)
                    {
                        // Punch
                        var punchPacket = new PunchPacket();
                        CreatePacket(packetId, punchPacket, out var punchMemory); // CreatePacketCode (no relay)
                        this.SendPacketWithoutRelay(endpoint, punchMemory, default);

                        packet = new(ownNetNode.Address);
                    }
                    else
                    {
                        packet = new();
                    }

                    CreatePacket(packetId, packet, out var rentMemory); // CreatePacketCode (no relay)
                    this.SendPacketWithoutRelay(endpoint, rentMemory, default);
                }
            }
            else if (this.netBase.RespondPacketFunc is { } func)
            {
                var memory = toBeShared.Slice(toBeShared.Length - span.Length).Memory;
                if (func(packetId, packetType, memory) is { } rentMemory)
                {
                    // CreatePacket(packetId, packet, out var rentMemory);
                    this.SendPacketWithRelay(endpoint, rentMemory, incomingRelay, relayNumber);
                }
            }
        }
        else if (packetUInt16 < 256)
        {// Packet response types (128-255), Server -> Client (Response)
            Item? item;
            var sentMics = 0L;
            using (this.items.LockObject.EnterScope())
            {
                var attempt = 0;
                if (!this.items.PacketIdChain.TryGetValue(packetId, out item))
                {// The response may answer a retry, whose id is the id of the item plus the attempt number.
                    for (attempt = 1; attempt <= this.maxRetryIds; attempt++)
                    {
                        if (this.items.PacketIdChain.TryGetValue(packetId - (ulong)attempt, out item))
                        {
                            break;
                        }
                    }
                }

                if (item is not null)
                {
                    var earlierSentMics = item.EarlierSentMics;
                    if (item.ExpectedResponseType != packetUInt16 ||
                        (item.ResponseEndpoint is { } expectedEndpoint && !expectedEndpoint.Equals(endpoint)) ||
                        attempt > (earlierSentMics?.Count ?? 0))
                    {// The last condition: no attempt has used this id.
                        return;
                    }

                    // The round-trip time is measured from the attempt that the response answers.
                    sentMics = earlierSentMics is not null && attempt < earlierSentMics.Count ? earlierSentMics[attempt] : item.SentMics;
                    if (item.IsAttemptUnknown)
                    {// The attempts share one id, so the answered attempt is unknown. Measured from the first one, the time is never shorter than the real round trip.
                        sentMics = item.FirstSentMics;
                    }

                    item.Remove();
                }
            }

            if (item is not null)
            {
                if (NetConstants.LogLowLevelNet)
                {
                    this.logger.GetWriter(LogLevel.Debug)?.Write($"{this.netTerminal.NetTerminalString} received {toBeShared.Span.Length} {packetType.ToString()}");
                }

                var elapsedMics = currentSystemMics > sentMics ? (int)(currentSystemMics - sentMics) : 0;
                var response = new NetResponse(NetResult.Success, 0, elapsedMics, toBeShared.IncrementAndShare());
                if (!item.ResponseTcs.TrySetResult(response))
                {
                    response.Return();
                }
            }
        }
    }

    internal NetResult SendPacket(NetAddress netAddress, BytePool.RentedMemory dataToBeMoved, TaskCompletionSource<NetResponse>? responseTcs, int relayNumber, EndpointResolution endpointResolution, bool incomingRelay)
        => this.SendPacket(netAddress, dataToBeMoved, responseTcs, relayNumber, endpointResolution, incomingRelay, out _);

    internal unsafe NetResult SendPacketWithRelay(NetEndpoint endpoint, BytePool.RentedMemory dataToBeMoved, bool incomingRelay, int relayNumber)
    {
        var length = dataToBeMoved.Span.Length;
        if (length < PacketHeader.Length ||
            length > NetConstants.MaxPacketLength)
        {
            dataToBeMoved.Return();
            return NetResult.InvalidData;
        }

        var circuit = incomingRelay ? this.netTerminal.IncomingCircuit : this.netTerminal.OutgoingCircuit;
        if (relayNumber > 0)
        {// The minimum number of relays
            if (circuit.NumberOfRelays < relayNumber)
            {
                dataToBeMoved.Return();
                return NetResult.InvalidRelay;
            }
        }
        else if (relayNumber < 0)
        {// The target relay
            if (circuit.NumberOfRelays < -(long)relayNumber)
            {
                dataToBeMoved.Return();
                return NetResult.InvalidRelay;
            }
        }

        if (relayNumber == 0)
        {// No relay
            var span = dataToBeMoved.Span;
            BitConverter.TryWriteBytes(span, (RelayId)0); // SourceRelayId
            span = span.Slice(sizeof(RelayId));
            BitConverter.TryWriteBytes(span, endpoint.RelayId); // DestinationRelayId
        }
        else
        {// Relay
            if (!circuit.RelayKey.TryEncrypt(relayNumber, new NetAddress(endpoint), dataToBeMoved.Span, out var encrypted, out endpoint))
            {
                dataToBeMoved.Return();
                return NetResult.InvalidRelay;
            }

            dataToBeMoved.Return();
            dataToBeMoved = encrypted;
        }

        if (endpoint.EndPoint is null)
        {
            dataToBeMoved.Return();
            return NetResult.InvalidEndpoint;
        }

        return this.AddWithoutResponse(endpoint.EndPoint, dataToBeMoved, true, 0);
    }

    internal unsafe NetResult SendPacketWithoutRelay(NetEndpoint endpoint, BytePool.RentedMemory dataToBeMoved, TaskCompletionSource<NetResponse>? responseTcs, bool isReply = true)
    {// isReply: a packet without a response is a reply to another node, which is sent after everything else. Otherwise it is a frame of a connection (Ack, Close, Knock), which is sent first.
        // Both kinds have a limited queue and a limited part of a round. Beyond that, a packet is dropped like a lost datagram.
        var length = dataToBeMoved.Span.Length;
        if (length < PacketHeader.Length ||
            length > NetConstants.MaxPacketLength)
        {
            dataToBeMoved.Return();
            return NetResult.InvalidData;
        }

        if (!endpoint.IsValid)
        {
            dataToBeMoved.Return();
            return NetResult.InvalidEndpoint;
        }

        // PacketHeaderCode
        var span = dataToBeMoved.Span;
        BitConverter.TryWriteBytes(span, (RelayId)0); // SourceRelayId
        span = span.Slice(sizeof(RelayId));
        BitConverter.TryWriteBytes(span, endpoint.RelayId); // DestinationRelayId
        if (responseTcs is null)
        {
            return this.AddWithoutResponse(endpoint.EndPoint, dataToBeMoved, isReply, isReply ? 0 : GetFrameDestination(endpoint.EndPoint, endpoint.RelayId));
        }

        var packetId = BitConverter.ToUInt64(dataToBeMoved.Span.Slice(RelayHeader.RelayIdLength + 6)); // PacketId
        var expectedResponseType = (ushort)(BitConverter.ToUInt16(dataToBeMoved.Span.Slice(RelayHeader.RelayIdLength + sizeof(uint))) + 128);
        var item = new Item(endpoint.EndPoint, packetId, dataToBeMoved, responseTcs, expectedResponseType, endpoint);
        using (this.items.LockObject.EnterScope())
        {
            if (this.stopped)
            {
                item.MemoryOwner.Return();
                return NetResult.Closed;
            }

            item.Goshujin = this.items;
        }

        return NetResult.Success;
    }

    internal void Stop()
    {
        Item[] pending;
        using (this.items.LockObject.EnterScope())
        {
            this.stopped = true;
            pending = this.items.ToArray();
            this.items.ClearAll();
            NetSender.ReturnQueuedMemory(this.frames);
            this.frameDestinations.Clear();
            Array.Clear(this.queuedFramesPerDestination);
            Volatile.Write(ref this.sentFrames, this.queuedFrames);
            NetSender.ReturnQueuedMemory(this.replies);
        }

        foreach (var item in pending)
        {
            item.MemoryOwner.Return();
            item.ResponseTcs.TrySetResult(new(NetResult.Closed));
        }
    }

    private unsafe NetResult SendPacket(NetAddress netAddress, BytePool.RentedMemory dataToBeMoved, TaskCompletionSource<NetResponse>? responseTcs, int relayNumber, EndpointResolution endpointResolution, bool incomingRelay, out Item? item)
    {
        item = default;
        var length = dataToBeMoved.Span.Length;
        if (length < PacketHeader.Length ||
            length > NetConstants.MaxPacketLength)
        {
            dataToBeMoved.Return();
            return NetResult.InvalidData;
        }

        var circuit = incomingRelay ? this.netTerminal.IncomingCircuit : this.netTerminal.OutgoingCircuit;
        if (relayNumber > 0)
        {// The minimum number of relays
            if (circuit.NumberOfRelays < relayNumber)
            {
                dataToBeMoved.Return();
                return NetResult.InvalidRelay;
            }
        }
        else if (relayNumber < 0)
        {// The target relay
            if (circuit.NumberOfRelays < -(long)relayNumber)
            {
                dataToBeMoved.Return();
                return NetResult.InvalidRelay;
            }
        }

        var packetId = BitConverter.ToUInt64(dataToBeMoved.Span.Slice(RelayHeader.RelayIdLength + 6)); // PacketHeaderCode
        var expectedResponseType = (ushort)(BitConverter.ToUInt16(dataToBeMoved.Span.Slice(RelayHeader.RelayIdLength + sizeof(uint))) + 128);
        NetEndpoint endpoint;
        if (relayNumber == 0)
        {// No relay
            if (!this.netTerminal.TryCreateEndpoint(ref netAddress, endpointResolution, out endpoint))
            {
                dataToBeMoved.Return();
                return NetResult.NoNetwork;
            }

            var span = dataToBeMoved.Span;
            BitConverter.TryWriteBytes(span, (RelayId)0); // SourceRelayId
            span = span.Slice(sizeof(RelayId));
            BitConverter.TryWriteBytes(span, netAddress.RelayId); // DestinationRelayId
        }
        else
        {// Relay
            if (relayNumber > 0 && netAddress != NetAddress.Relay &&
                endpointResolution is EndpointResolution.Ipv4 or EndpointResolution.Ipv6)
            {// Encode an explicit family without relying on this host's reachability of the destination.
                // The address of the other family is removed from the address itself: an endpoint created only for that would be allocated for every frame of a relayed connection.
                if (!TrySelectAddressFamily(ref netAddress, endpointResolution == EndpointResolution.Ipv4))
                {
                    dataToBeMoved.Return();
                    return NetResult.NoNetwork;
                }
            }

            if (!circuit.RelayKey.TryEncrypt(relayNumber, netAddress, dataToBeMoved.Span, out var encrypted, out endpoint))
            {
                dataToBeMoved.Return();
                return NetResult.InvalidRelay;
            }

            dataToBeMoved.Return();
            dataToBeMoved = encrypted;
        }

        if (endpoint.EndPoint is null)
        {
            dataToBeMoved.Return();
            return NetResult.InvalidEndpoint;
        }

        if (responseTcs is null)
        {// A frame of a connection. With relays, endpoint is the first relay of the circuit, and the frame is counted for the address behind the circuit.
            var destination = relayNumber == 0 ? GetFrameDestination(endpoint.EndPoint, endpoint.RelayId) : GetFrameDestination(netAddress);
            return this.AddWithoutResponse(endpoint.EndPoint, dataToBeMoved, false, destination);
        }

        item = new Item(endpoint.EndPoint, packetId, dataToBeMoved, responseTcs, expectedResponseType, relayNumber == 0 ? endpoint : null);
        using (this.items.LockObject.EnterScope())
        {
            if (this.stopped)
            {
                item.MemoryOwner.Return();
                item = default;
                return NetResult.Closed;
            }

            item.Goshujin = this.items;

            // Send immediately (This enhances performance in a local environment, but since it's meaningless in an actual network, it has been disabled)
            /*var netSender = this.netTerminal.NetSender;
            if (!item.Ack)
            {// Without ack
                netSender.SendImmediately(item.EndPoint, item.MemoryOwner.Span);
                item.Goshujin = null;
            }
            else
            {// Ack (sent list)
                netSender.SendImmediately(item.EndPoint, item.MemoryOwner.Span);
                item.SentMics = netSender.CurrentSystemMics;
                item.SentCount++;
                this.items.ToSendListChain.Remove(item);
                this.items.SentListChain.AddLast(item);
            }*/
        }

        // this.logger.GetWriter(LogLevel.Debug)?.Write("AddSendPacket");

        return NetResult.Success;
    }

    private NetResult AddWithoutResponse(IPEndPoint endPoint, BytePool.RentedMemory dataToBeMoved, bool isReply, int destination)
    {// destination: the hash of the destination of a frame. It is not used for a reply.
        NetResult result;
        using (this.items.LockObject.EnterScope())
        {
            if (this.stopped)
            {
                result = NetResult.Closed;
            }
            else if (!isReply)
            {
                // A peer decides how many frames are created for it (a response to every knock, an acknowledgement of every small block).
                // A destination may therefore use a part of the free space only: its frames cannot fill the queue, and the frames of the other connections are still accepted and do not wait long behind them.
                var slot = (ushort)(destination & (FrameDestinationSlots - 1));
                if (this.queuedFramesPerDestination[slot] < (MaxQueuedFrames - this.frames.Count) / FrameDestinationShare)
                {
                    this.queuedFramesPerDestination[slot]++;
                    Volatile.Write(ref this.queuedFrames, this.queuedFrames + 1);
                    this.frameDestinations.Enqueue(slot);
                    this.frames.Enqueue(new(endPoint, dataToBeMoved));
                    return NetResult.Success;
                }

                // Too many frames are waiting. The frame is dropped like a lost datagram: the peer sends its gene or its knock again, and a connection whose close frame is lost ends by its timeout.
                result = NetResult.InvalidOperation;
            }
            else if (this.replies.Count < MaxQueuedReplies)
            {
                this.replies.Enqueue(new(endPoint, dataToBeMoved));
                return NetResult.Success;
            }
            else
            {// Too many replies are waiting. The reply is dropped like a lost datagram, and the other node sends its request again.
                result = NetResult.InvalidOperation;
            }
        }

        dataToBeMoved.Return();
        return result;
    }

    private void QueueConnectResponse(NetEndpoint endpoint, ConnectPacket request, ulong packetId, bool incomingRelay, int relayNumber)
    {
        var relayKey = relayNumber > 0 ? (incomingRelay ? this.netTerminal.IncomingCircuit : this.netTerminal.OutgoingCircuit).RelayKey : null;
        if (Interlocked.Increment(ref this.pendingConnects) > MaxPendingConnects)
        {// The thread pool cannot keep up with the handshakes. The packet is dropped like a lost datagram, and the client sends it again.
            Interlocked.Decrement(ref this.pendingConnects);
            return;
        }

        _ = Task.Run(() =>
        {
            using var pendingConnect = new PendingConnect(this); // Also when the handshake is rejected or throws.
            var packet = new ConnectPacketResponse(this.netBase.DefaultAgreement, endpoint);
            if (!this.netTerminal.ConnectionTerminal.PrepareServerSide(endpoint, request, packet, relayNumber, relayKey, incomingRelay))
            {
                return;
            }

            CreatePacket(packetId, packet, out var rentMemory); // CreatePacketCode (no relay)
            // this.SendPacketWithoutRelay(endpoint, rentMemory, default);
            this.SendPacketWithRelay(endpoint, rentMemory, incomingRelay, relayNumber);
        });
    }
}
