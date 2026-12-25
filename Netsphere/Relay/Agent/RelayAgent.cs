// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Netsphere.Core;

namespace Netsphere.Relay;

/// <summary>
/// Allocates relays and forwards packets on a relay server.
/// </summary>
public partial class RelayAgent
{
    internal const int MaxExchanges = 16_384; // An exchange uses two of the 65,535 relay ids. With at most half of them in use, a free id is found after two draws on average.
    internal const int MaxSendItems = 4_096; // Datagrams that wait for the sender: about 80 ms of its capacity and the size of the packet pool. More are dropped like lost datagrams.

    private const long CleanIntervalMics = 10_000_000; // 10 seconds
    private const long UnrestrictedRetensionMics = 60_000_000; // 1 minute
    private const int EndPointCacheSize = 100;
    private const int MaxGrantersWithoutCleanup = 8; // An endpoint with more granters is searched for expired grants, see EndPointItem.SetGranter().

    internal enum EndpointOperation
    {
        None, // Resolve and cache the endpoint without changing its restriction.
        Lookup, // Query only: an unknown endpoint is not added to the cache.
        Update,
        SetUnrestricted,
        SetRestricted,
    }

    [ValueLinkObject]
    private partial class EndPointItem
    {
        [Link(Primary = true, Name = "LinkedList", Type = ChainType.LinkedList)]
        public EndPointItem(NetAddress netAddress, IPEndPoint? endPoint)
        {
            this.NetAddress = netAddress;
            this.EndPoint = endPoint;
        }

        [Link(Type = ChainType.Unordered, GenerateValue = false)]
        public NetAddress NetAddress { get; }

        public IPEndPoint? EndPoint { get; }

        /// <summary>
        /// Gets or sets when a grant was made or renewed for the last time by anyone, or zero if the endpoint is restricted.
        /// </summary>
        public long UnrestrictedMics { get; internal set; }

        /// <summary>
        /// Gets or sets a value indicating whether the grant is valid for every exchange. Only <see cref="GetEndPoint_NotThreadSafe"/> makes such a grant.
        /// </summary>
        public bool GrantedForAll { get; internal set; }

        // The outer relay id of each exchange whose owner sent a packet to the endpoint, and when it did so for the last time.
        // The id is stored instead of the exchange, so that the cache does not keep a removed exchange and its connection alive.
        private Dictionary<RelayId, long>? granters;
        private long granterCleanupMics; // When the expired grants were removed from the dictionary for the last time.

        /// <summary>
        /// Determines whether the owner of an exchange granted the endpoint within the retention time.
        /// </summary>
        /// <param name="outerRelayId">The outer relay id of the exchange.</param>
        /// <param name="currentMics">The current time.</param>
        /// <param name="renew"><see langword="true"/> to renew the grant if it is valid.</param>
        /// <returns><see langword="true"/> if the endpoint may send to the exchange without restriction.</returns>
        public bool IsGrantedBy(RelayId outerRelayId, long currentMics, bool renew)
        {
            if (this.granters is not { } granters)
            {
                return false;
            }

            ref var mics = ref CollectionsMarshal.GetValueRefOrNullRef(granters, outerRelayId);
            if (Unsafe.IsNullRef(ref mics) || currentMics - mics > UnrestrictedRetensionMics)
            {
                return false;
            }

            if (renew)
            {
                mics = currentMics;
            }

            return true;
        }

        /// <summary>
        /// Records that the owner of an exchange granted the endpoint.
        /// </summary>
        /// <param name="outerRelayId">The outer relay id of the exchange.</param>
        /// <param name="currentMics">The current time.</param>
        public void SetGranter(RelayId outerRelayId, long currentMics)
        {
            var granters = this.granters;
            if (granters is null)
            {
                this.granters = granters = new();
                this.granterCleanupMics = currentMics;
            }

            ref var mics = ref CollectionsMarshal.GetValueRefOrAddDefault(granters, outerRelayId, out var exists);
            mics = currentMics;
            if (!exists && granters.Count > MaxGrantersWithoutCleanup && currentMics - this.granterCleanupMics > UnrestrictedRetensionMics)
            {// Exchanges come and go, and each one that used the endpoint leaves its id here. The scan runs at most once per retention time, so it costs nothing per packet.
                this.granterCleanupMics = currentMics;
                foreach (var x in granters)
                {
                    if (currentMics - x.Value > UnrestrictedRetensionMics)
                    {
                        granters.Remove(x.Key); // Removing does not invalidate the enumerator.
                    }
                }
            }
        }

        /// <summary>
        /// Removes the grant of an exchange.
        /// </summary>
        /// <param name="outerRelayId">The outer relay id of the exchange.</param>
        public void RemoveGranter(RelayId outerRelayId)
            => this.granters?.Remove(outerRelayId);

        /// <summary>
        /// Makes the endpoint restricted for every exchange.
        /// </summary>
        public void ClearGrants()
        {
            this.UnrestrictedMics = 0;
            this.GrantedForAll = false;
            this.granters = null;
        }
    }

    internal RelayAgent(IRelayControl relayControl, NetTerminal netTerminal)
    {
        this.relayControl = relayControl;
        this.netTerminal = netTerminal;
        this.logger = this.netTerminal.LogUnit.RootLogService.GetLogger<RelayAgent>();
    }

    #region FieldAndProperty

    /// <summary>
    /// Gets the number of relays that this node currently provides.
    /// </summary>
    public int NumberOfExchanges
    {
        get
        {
            using (this.items.LockObject.EnterScope())
            {
                return this.items.Count;
            }
        }
    }

    private readonly ILogger logger;
    private readonly IRelayControl relayControl;
    private readonly NetTerminal netTerminal;

    private readonly RelayExchange.GoshujinClass items = new();

    private readonly EndPointItem.GoshujinClass endPointCache = new();
    private readonly ConcurrentQueue<NetSender.Item> sendItems = new();

    private long lastCleanMics;
    private bool stopped;

    /// <summary>
    /// Gets a value indicating whether the sender cannot keep up with the forwarded datagrams.<br/>
    /// Without a limit the queue hides the overload from the end points: nothing is lost, the delay grows, and each waiting datagram keeps a packet buffer.
    /// </summary>
    private bool IsSendQueueFull
        => this.sendItems.Count >= MaxSendItems; // using (this.items.LockObject.EnterScope()): no other thread enqueues, and only the sender dequeues, so reading the count is cheap.

    #endregion

    /// <inheritdoc/>
    public override string ToString()
    {
        var sb = new StringBuilder();
        using (this.items.LockObject.EnterScope())
        {
            foreach (var x in this.items)
            {
                sb.AppendLine($"[{x.InnerRelayId}]{x.ServerConnection.DestinationEndpoint} - [{x.OuterRelayId}]{x.OuterEndpoint}");
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Allocates a relay exchange for the connection.
    /// </summary>
    /// <param name="serverConnection">The inner connection of the exchange.</param>
    /// <param name="block">The assignment request.</param>
    /// <param name="innerRelayId">The relay id used by the inner node.</param>
    /// <param name="outerRelayId">The relay id used by outer nodes.</param>
    /// <param name="relayPoint">The initial relay points, granted before the exchange is published so that the first packet cannot exhaust it.</param>
    /// <returns>The allocation result.</returns>
    public RelayResult AddExchange(ServerConnection serverConnection, AssignRelayBlock block, out RelayId innerRelayId, out RelayId outerRelayId, long relayPoint = 0)
    {
        innerRelayId = 0;
        outerRelayId = 0;
        if (block.InnerKeyAndNonce is not { Length: Aegis128L.KeySize + Aegis128L.NonceSize })
        {
            return RelayResult.InvalidEndpoint;
        }

        using (this.items.LockObject.EnterScope())
        {
            if (this.stopped)
            {
                return RelayResult.ConnectionFailure;
            }

            if (serverConnection.InnerRelayId != 0 && this.items.RelayIdChain.ContainsKey(serverConnection.InnerRelayId))
            {
                return RelayResult.DuplicateEndpoint;
            }

            if (this.items.Count >= Math.Min(this.relayControl.MaxRelayExchanges, MaxExchanges))
            {// The second limit keeps relay ids free: the loops below would not end without one, and they hold the lock.
                return RelayResult.RelayExchangeLimit;
            }

            while (true)
            {
                innerRelayId = (RelayId)RandomVault.Default.NextUInt32();
                if (innerRelayId != 0 && !this.items.RelayIdChain.ContainsKey(innerRelayId))
                {
                    break;
                }
            }

            while (true)
            {
                outerRelayId = (RelayId)RandomVault.Default.NextUInt32();
                if (outerRelayId != 0 && outerRelayId != innerRelayId && !this.items.RelayIdChain.ContainsKey(outerRelayId))
                {
                    break;
                }
            }

            // An exchange that was removed within the last minute may have used the same outer relay id. The new exchange does not inherit its grants.
            var endPointItem = this.endPointCache.LinkedListChain.First;
            while (endPointItem is not null)
            {
                endPointItem.RemoveGranter(outerRelayId);
                endPointItem = endPointItem.LinkedListLink.Next;
            }

            var exchange = new RelayExchange(this.relayControl, innerRelayId, outerRelayId, serverConnection, block);
            exchange.RelayPoint = Math.Clamp(relayPoint, 0, this.relayControl.DefaultMaxRelayPoint);
            this.items.Add(exchange);
        }

        return RelayResult.Success;
    }

    /// <summary>
    /// Adds relay points to a relay that this node provides, for example after a payment. The total is limited to <see cref="IRelayControl.DefaultMaxRelayPoint"/>.
    /// </summary>
    /// <param name="relayId">The inner or the outer relay id.</param>
    /// <param name="relayPoint">The number of points to add, or a negative number to subtract points.</param>
    /// <returns>The change that was applied, or zero if the relay does not exist.</returns>
    public long AddRelayPoint(RelayId relayId, long relayPoint)
    {
        using (this.items.LockObject.EnterScope())
        {
            var exchange = this.items.RelayIdChain.FindFirst(relayId);
            if (exchange is null)
            {
                return 0;
            }

            var prev = exchange.RelayPoint;
            if (relayPoint >= 0)
            {
                exchange.RelayPoint += Math.Min(relayPoint, Math.Max(0, this.relayControl.DefaultMaxRelayPoint - prev));
            }
            else
            {
                exchange.RelayPoint -= relayPoint == long.MinValue ? prev : Math.Min(prev, -relayPoint);
            }

            return exchange.RelayPoint - prev;
        }
    }

    /// <summary>
    /// Removes relays that are not used any more. The library calls this method periodically.
    /// </summary>
    public void Clean()
    {
        if (Mics.FastSystem - this.lastCleanMics < CleanIntervalMics)
        {
            return;
        }

        using (this.items.LockObject.EnterScope())
        {
            if (Mics.FastSystem - this.lastCleanMics < CleanIntervalMics)
            {
                return;
            }

            this.lastCleanMics = Mics.FastSystem;
            TemporaryList<RelayExchange> deleteList = default;
            foreach (var x in this.items)
            {
                if (this.lastCleanMics - x.LastAccessMics > x.RelayRetensionMics ||
                    !x.ServerConnection.IsOpen)
                {
                    deleteList.Add(x);
                }
            }

            foreach (var x in deleteList)
            {
                if (NetConstants.LogRelay)
                {
                    this.logger.GetWriter(LogLevel.Information)?.Write($"Removed (Clean) {x.ToString()}");
                }

                x.Remove();
            }
        }
    }

    internal void ProcessSetupRelay(TransmissionContext transmissionContext)
    {
        if (!TinyhandSerializer.TryDeserialize<SetupRelayBlock>(transmissionContext.RentMemory.Memory.Span, out var t))
        {
            transmissionContext.Return();
            transmissionContext.SendResultAndForget(NetResult.DeserializationFailed);
            return;
        }

        transmissionContext.Return();

        if (!t.OuterEndpoint.IsValid || t.OuterEndpoint.RelayId == 0 ||
            t.OuterKeyAndNonce is not { Length: Aegis128L.KeySize + Aegis128L.NonceSize })
        {
            transmissionContext.SendAndForget(new SetupRelayResponse(RelayResult.InvalidEndpoint), SetupRelayBlock.DataId);
            return;
        }

        var serverConnection = transmissionContext.ServerConnection;
        if (serverConnection.InnerRelayId == 0)
        {
            transmissionContext.SendAndForget(new SetupRelayResponse(RelayResult.InvalidEndpoint), SetupRelayBlock.DataId);
            return;
        }

        using (this.items.LockObject.EnterScope())
        {
            var exchange = this.items.RelayIdChain.FindFirst(serverConnection.InnerRelayId);
            if (exchange is null || !ReferenceEquals(exchange.ServerConnection, serverConnection))
            {// A connection whose exchange was released keeps its stale id; it must not configure an exchange that reused the id.
                transmissionContext.SendAndForget(new SetupRelayResponse(RelayResult.InvalidEndpoint), SetupRelayBlock.DataId);
                return;
            }

            exchange.OuterEndpoint = t.OuterEndpoint;
            exchange.OuterKeyAndNonce = t.OuterKeyAndNonce;
            transmissionContext.SendAndForget(new SetupRelayResponse(RelayResult.Success), SetupRelayBlock.DataId);
        }
    }

    internal bool ProcessRelay(NetEndpoint endpoint, RelayId destinationRelayId, BytePool.RentedMemory source, out BytePool.RentedMemory decrypted)
    {// This is all the code that performs the actual relay processing.
        decrypted = default;
        if (source.Owner is null || source.Length < Packet.PacketHeader.Length || source.Length > NetConstants.MaxPacketLength)
        {// Invalid data
            return false;
        }

        // Setup, cleanup, IPv4 and IPv6 reception share exchange and endpoint state.
        using var scope = this.items.LockObject.EnterScope();
        if (this.stopped)
        {
            return false;
        }

        var span = source.Span.Slice(RelayHeader.RelayIdLength);
        var exchange = this.items.RelayIdChain.FindFirst(destinationRelayId);
        if (exchange is null)
        {
            goto Exit;
        }

        var serverConnection = exchange.ServerConnection;
        if (exchange.InnerRelayId == destinationRelayId)
        {// InnerRelayId: Inner(Originator or Inner relay) -> Self or Outer relay
            if (!serverConnection.DestinationEndpoint.EndPointEquals(endpoint))
            {// Despite coming from the inner node, the endpoint does not match.
                if (NetConstants.LogLowRelay)
                {
                    this.logger.GetWriter(LogLevel.Information)?.Write($"Inner({endpoint}) : invalid endpoint");
                }

                goto Exit;
            }

            // Inner Decrypt (RelayTagCode): source=Relay source id(2), destination id(2), salt(4), Data, Tag(16)
            if (!RelayHelper.TryDecrypt(exchange.InnerKeyAndNonce, ref source, out span))
            {
                if (NetConstants.LogLowRelay)
                {
                    this.logger.GetWriter(LogLevel.Information)?.Write($"Inner({endpoint}) : decryption failue2");
                }

                goto Exit;
            }

            // The owner of the exchange is alive. Its control connection carries no packets of its own while the relay is in use,
            // and must not be closed as unused. Packets with the outer relay id are not authenticated, so they do not count.
            serverConnection.UpdateLastEventMics();

            // Since it comes from the inner, it is a packet that starts with RelayHeader.
            if (span.Length < RelayHeader.Length)
            {// Invalid data
                goto Exit;
            }

            // Decrypt
            var salt4 = MemoryMarshal.Read<uint>(span);
            var headerSpan = span;
            span = span.Slice(sizeof(uint));

            Span<byte> nonce32 = stackalloc byte[32];
            RelayHelper.CreateNonce(salt4, serverConnection.EmbryoSalt, serverConnection.EmbryoSecret, nonce32);
            if (!Aegis256.TryDecrypt(span, span, nonce32, serverConnection.EmbryoKey, default, 0))
            {
                if (NetConstants.LogLowRelay)
                {
                    this.logger.GetWriter(LogLevel.Information)?.Write($"Inner({endpoint}) : decryption failue");
                }

                goto Exit;
            }

            var relayHeader = MemoryMarshal.Read<RelayHeader>(headerSpan);
            if (relayHeader.Zero == 0)
            { // Decrypted. Process the packet on this node.
                if (source.Length < RelayHeader.Length + Packet.PacketHeader.Length)
                {
                    goto Exit;
                }

                span = span.Slice(RelayHeader.Length - RelayHeader.PlainLength - RelayHeader.RelayIdLength);
                decrypted = source.Slice(RelayHeader.Length);
                // decrypted = source.Owner.AsMemory(RelayHeader.Length, span.Length);
                if (relayHeader.NetAddress == NetAddress.Relay)
                {// Initiator -> This node
                    if (!exchange.DecrementAndCheck())
                    {
                        goto Exit;
                    }

                    MemoryMarshal.Write(span, endpoint.RelayId); // SourceRelayId
                    span = span.Slice(sizeof(RelayId));
                    MemoryMarshal.Write(span, destinationRelayId); // DestinationRelayId

                    if (NetConstants.LogLowRelay)
                    {
                        this.logger.GetWriter(LogLevel.Information)?.Write($"Inner({endpoint}) -> this({destinationRelayId}) Self");
                    }

                    return true;
                }
                else
                {// Initiator -> Other (unrestricted)
                    if (exchange.OuterEndpoint.IsValid)
                    {// Inner relay
                        if (NetConstants.LogLowRelay)
                        {
                            this.logger.GetWriter(LogLevel.Information)?.Write($"Inner({endpoint}) -> this({destinationRelayId}): OuterEndpoint is already set");
                        }

                        goto Exit;
                    }

                    if (this.IsSendQueueFull)
                    {// Dropped like a lost datagram, before it makes a grant or costs a relay point.
                        goto Exit;
                    }

                    MemoryMarshal.Write(span, exchange.OuterRelayId); // SourceRelayId
                    span = span.Slice(sizeof(RelayId));
                    MemoryMarshal.Write(span, relayHeader.NetAddress.RelayId); // DestinationRelayId

                    var packetType = MemoryMarshal.Read<Netsphere.Packet.PacketType>(span.Slice(sizeof(RelayId) + sizeof(uint)));
                    // Only the client side of a connection sends Connect and Protected. Protected opens the path for the replies again
                    // after the grant has expired or was removed from the cache; the packets of an inner server (responses) open nothing.
                    var operation = packetType is Packet.PacketType.Connect or Packet.PacketType.Protected ? EndpointOperation.SetUnrestricted : EndpointOperation.Update;

                    // Close -> EndPointOperation.SetRestricted ?

                    var ep2 = this.GetEndPointCore(relayHeader.NetAddress, operation, exchange); // The grant is valid for this exchange only.
                    if (ep2.EndPoint is not null && exchange.DecrementAndCheck())
                    {
                        decrypted.IncrementAndShare();
                        this.sendItems.Enqueue(new(ep2.EndPoint, decrypted));
                    }

                    if (NetConstants.LogLowRelay)
                    {
                        this.logger.GetWriter(LogLevel.Information)?.Write($"Inner({endpoint}) -> this({destinationRelayId}) -> {relayHeader.NetAddress}: {decrypted.Memory.Length} bytes {exchange.OuterRelayId}->{relayHeader.NetAddress.RelayId}");
                    }
                }
            }
            else
            {// Not decrypted. Relay the packet to the next node.
                if (exchange.OuterEndpoint.EndPoint is { } ep)
                {// -> Outer relay
                    if (this.IsSendQueueFull)
                    {// Dropped like a lost datagram, before it costs a relay point.
                        goto Exit;
                    }

                    if (!exchange.DecrementAndCheck())
                    {
                        goto Exit;
                    }

                    // Outer Encrypt (RelayTagCode)
                    RelayHelper.Encrypt(exchange.OuterKeyAndNonce, ref source);

                    MemoryMarshal.Write(source.Span, exchange.OuterRelayId);
                    MemoryMarshal.Write(source.Span.Slice(sizeof(RelayId)), exchange.OuterEndpoint.RelayId);
                    source.IncrementAndShare();
                    this.sendItems.Enqueue(new(ep, source));

                    if (NetConstants.LogLowRelay)
                    {
                        this.logger.GetWriter(LogLevel.Information)?.Write($"Inner({endpoint}) -> this({destinationRelayId}) -> Outer({exchange.OuterEndpoint}): {source.Memory.Length} bytes");
                    }
                }
                else
                {// No outer relay. Discard
                    if (NetConstants.LogLowRelay)
                    {
                        this.logger.GetWriter(LogLevel.Information)?.Write($"Inner({endpoint}) -> relay: No outer relay");
                    }
                }
            }
        }
        else
        {// OuterRelayId: Outer(Outer relay or unrestricted) -> Inner relay
            if (this.IsSendQueueFull)
            {// Dropped like a lost datagram, before it uses the interval of the unknown nodes, the time of the encryption, or a relay point.
                goto Exit;
            }

            if (exchange.OuterEndpoint.IsValid)
            {// Not outermost relay
                if (exchange.OuterEndpoint.EndPointEquals(endpoint))
                {// Outer relay -> Inner: Encrypt
                    // Outer Decrypt (RelayTagCode)
                    if (MemoryMarshal.Read<RelayId>(source.Span) != 0 &&
                        !RelayHelper.TryDecrypt(exchange.OuterKeyAndNonce, ref source, out span))
                    {
                        if (NetConstants.LogLowRelay)
                        {
                            this.logger.GetWriter(LogLevel.Information)?.Write($"Outer({endpoint}) : decryption failue2");
                        }

                        goto Exit;
                    }
                }
                else
                {// Other (unrestricted or restricted)
                    if (NetConstants.LogLowRelay)
                    {// Packets from endpoints other than the outer relay are not accepted.
                        this.logger.GetWriter(LogLevel.Information)?.Write($"Outer({endpoint}) : not accepted");
                    }

                    goto Exit;
                }
            }
            else
            {// Outermost relay
                // Other (unrestricted or restricted)
                // Unknown senders must not fill the cache. A grant counts only for the exchange whose owner sent a packet to the sender:
                // otherwise a node that one owner contacted could send without limit to every exchange of this relay, at the cost of their relay points.
                var ep2 = this.GetEndPointCore(new(endpoint), EndpointOperation.Lookup, exchange);
                if (!ep2.Unrestricted)
                {// Restricted
                    if (exchange.RestrictedIntervalMics != 0 &&
                       Mics.FastSystem > exchange.LastRestrictedMics + exchange.RestrictedIntervalMics)
                    {// Every packet of an unknown node costs a relay point, so both kinds share the one packet per interval.
                        if (exchange.AllowUnknownIncoming)
                        {// Unknown incoming
                            goto AcceptIncoming;
                        }

                        if (exchange.AllowOpenSesami)
                        {// Open sesami
                            var packetType = MemoryMarshal.Read<Netsphere.Packet.PacketType>(span.Slice(sizeof(uint)));
                            if (packetType == Packet.PacketType.OpenSesami)
                            {
                                goto AcceptIncoming;
                            }
                        }
                    }

                    // Discard
                    if (NetConstants.LogLowRelay)
                    {// Packets from endpoints other than the outer relay are not accepted.
                        this.logger.GetWriter(LogLevel.Information)?.Write($"Outermost({endpoint}) : discard");
                    }

                    goto Exit;

AcceptIncoming:
                    exchange.LastRestrictedMics = Mics.FastSystem;
                }
            }

            // An outermost relay receives ordinary packets even when their sender is another relay.
            // Only packets authenticated by the configured outer hop already contain our relay envelope.
            var needsRelayHeader = !exchange.OuterEndpoint.IsValid || MemoryMarshal.Read<RelayId>(source.Span) == 0;
            var extraLength = Aegis128L.MinTagSize + (needsRelayHeader ? RelayHeader.Length : 0);
            if (source.Length > NetConstants.MaxPacketLength - extraLength ||
                !source.Owner!.AsSpan().Overlaps(source.Span, out var offset) ||
                source.Length > source.Owner.Array.Length - offset - extraLength)
            {
                goto Exit;
            }

            if (needsRelayHeader)
            {// RelayId(Source/Destination), RelayHeader, Content(span)
                var sourceSpan = source.Owner.Array.AsSpan(offset + RelayHeader.RelayIdLength);
                span.CopyTo(sourceSpan.Slice(RelayHeader.Length));

                var contentLength = span.Length;

                // RelayHeader
                var relayHeader = new RelayHeader(exchange.NewSalt(), new(endpoint)); // A counter: a random salt would repeat, and with it the nonces of both encryption layers (see RelaySalt).
                MemoryMarshal.Write(sourceSpan, relayHeader);

                source = source.Owner.AsMemory(offset, RelayHeader.RelayIdLength + RelayHeader.Length + contentLength);
                span = source.Span.Slice(RelayHeader.RelayIdLength);
            }

            // Encrypt
            var salt4 = MemoryMarshal.Read<uint>(span);
            span = span.Slice(sizeof(uint));
            Span<byte> nonce32 = stackalloc byte[32];
            RelayHelper.CreateNonce(salt4, serverConnection.EmbryoSalt, serverConnection.EmbryoSecret, nonce32);
            Aegis256.Encrypt(span, span, nonce32, serverConnection.EmbryoKey, default, 0);

            // Inner Encrypt (RelayTagCode)
            RelayHelper.Encrypt(exchange.InnerKeyAndNonce, ref source);

            if (serverConnection.DestinationEndpoint.EndPoint is { } ep)
            {
                if (!exchange.DecrementAndCheck())
                {
                    goto Exit;
                }

                MemoryMarshal.Write(source.Span, exchange.InnerRelayId); // SourceRelayId
                MemoryMarshal.Write(source.Span.Slice(sizeof(RelayId)), serverConnection.DestinationEndpoint.RelayId); // DestinationRelayId
                source.IncrementAndShare();
                this.sendItems.Enqueue(new(ep, source));

                if (NetConstants.LogLowRelay)
                {// Packets from endpoints other than the outer relay are not accepted.
                    this.logger.GetWriter(LogLevel.Information)?.Write($"Outer({endpoint}) -> this({destinationRelayId}) -> {serverConnection.DestinationEndpoint} : {source.Memory.Length} bytes");
                }
            }
        }

Exit:
        decrypted = default;
        return false;
    }

    internal void Stop()
    {
        using (this.items.LockObject.EnterScope())
        {
            this.stopped = true;
            this.items.ClearAll();
            this.endPointCache.ClearAll();
            while (this.sendItems.TryDequeue(out var item))
            {
                item.MemoryOwner.Return();
            }
        }
    }

    internal void ProcessSend(NetSender netSender)
    {
        while (netSender.CanSend &&
            this.sendItems.TryDequeue(out var item))
        {
            netSender.Send_NotThreadSafe(item.EndPoint, item.MemoryOwner);
        }
    }

    internal (IPEndPoint? EndPoint, bool Unrestricted) GetEndPoint_NotThreadSafe(NetAddress netAddress, EndpointOperation operation)
    {
        using (this.items.LockObject.EnterScope())
        {
            return this.GetEndPointCore(netAddress, operation);
        }
    }

    internal PingRelayResponse? ProcessPingRelay(RelayId destinationRelayId)
    {
        using (this.items.LockObject.EnterScope())
        {
            var exchange = this.items.RelayIdChain.FindFirst(destinationRelayId);
            return exchange is null ? null : new PingRelayResponse(exchange);
        }
    }

    private (IPEndPoint? EndPoint, bool Unrestricted) GetEndPointCore(NetAddress netAddress, EndpointOperation operation, RelayExchange? exchange = null)
    {// Caller holds items.LockObject, which is not reentrant.
     // exchange: the exchange whose owner makes the grant (SetUnrestricted, Update), or to which the endpoint sends (Lookup).
     // Without it (GetEndPoint_NotThreadSafe) a grant is made for all exchanges, and the grant of any exchange is reported.
        var currentMics = Mics.FastSystem;
        netAddress = this.ToEndpointKey(netAddress);
        if (!this.endPointCache.NetAddressChain.TryGetValue(netAddress, out var item))
        {
            if (operation == EndpointOperation.Lookup)
            {// Unknown endpoints must not populate the bounded cache; otherwise unsolicited packets evict the known entries.
                return (null, false);
            }

            // The key has a single address family. Unlike NetStats.TryCreateEndpoint(), the own address is not replaced with the loopback address:
            // the reply would come from an address that neither this cache nor the connection of the inner node knows.
            NetEndpoint endpoint = default;
            if (!netAddress.TryCreateIpv6(ref endpoint))
            {
                netAddress.TryCreateIpv4(ref endpoint);
            }

            if (endpoint.EndPoint is null)
            {// Nothing can be sent to or received from this address. It must not take the place of a real endpoint or hold a grant.
                return (null, false);
            }

            if (this.endPointCache.Count >= EndPointCacheSize)
            {// Make room by removing the endpoint that was not used for the longest time, but keep the endpoints that hold a grant:
             // restricted endpoints are added for anyone (replies to unknown senders), and a connection without its grant receives nothing anymore.
                var victim = this.endPointCache.LinkedListChain.First;
                while (victim is not null && victim.UnrestrictedMics != 0 && currentMics - victim.UnrestrictedMics <= UnrestrictedRetensionMics)
                {
                    victim = victim.LinkedListLink.Next;
                }

                if (victim is null)
                {// Every endpoint holds a grant. Only another grant replaces the oldest one.
                    if (operation != EndpointOperation.SetUnrestricted)
                    {// Resolved, but not cached.
                        return (endpoint.EndPoint, false);
                    }

                    victim = this.endPointCache.LinkedListChain.First;
                }

                victim?.Goshujin = default;
            }

            item = new(netAddress, endpoint.EndPoint);
            this.endPointCache.Add(item);
        }
        else
        {
            this.endPointCache.LinkedListChain.AddLast(item);
        }

        var unrestricted = false;
        if (operation == EndpointOperation.SetUnrestricted)
        {// Unrestricted
            unrestricted = true;
            item.UnrestrictedMics = currentMics;
            if (exchange is null)
            {// For every exchange
                item.GrantedForAll = true;
            }
            else
            {// For the exchange whose owner sent the packet
                item.SetGranter(exchange.OuterRelayId, currentMics);
            }
        }
        else if (operation == EndpointOperation.SetRestricted)
        {// Restricted
            item.ClearGrants();
        }
        else if (item.UnrestrictedMics != 0)
        {// None, Lookup, Update. An endpoint without a grant stays restricted.
            var renew = operation == EndpointOperation.Update;
            if (currentMics - item.UnrestrictedMics > UnrestrictedRetensionMics)
            {// Restricted: the latest grant has expired, and the grants of the other exchanges are older.
                item.ClearGrants();
            }
            else if (exchange is null || item.GrantedForAll || item.IsGrantedBy(exchange.OuterRelayId, currentMics, renew))
            {// Unrestricted. An endpoint that only other exchanges granted stays restricted for this exchange, and the packets of this exchange do not renew the grants of the others.
                unrestricted = true;
                if (renew)
                {
                    item.UnrestrictedMics = currentMics;
                }
            }
        }

        return (item.EndPoint, unrestricted);
    }

    private NetAddress ToEndpointKey(NetAddress address)
    {// The cache answers "is this IP endpoint known?". Senders name dual-stack destinations and relay ids differ by direction,
     // while replies arrive from a single address family. Key by the family that TryCreateEndpoint(PreferIpv6) selects, without the relay id.
        if (address.IsValidIpv4 && address.IsValidIpv6)
        {
            return this.netTerminal.NetStats.IsIpv6Supported
                ? new(0, 0, address.Address6A, address.Address6B, address.Port)
                : new(0, address.Address4, 0, 0, address.Port);
        }

        return address.RelayId == 0 ? address : new(0, address);
    }
}
