// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Netsphere.Core;
using Netsphere.Crypto;
using Netsphere.Packet;
using Netsphere.Relay;

#pragma warning disable SA1202
#pragma warning disable SA1214
#pragma warning disable SA1401

namespace Netsphere;

// byte[32 = EmbryoKeyLength] Key, byte[16 = EmbryoIvLength] Iv

/// <summary>
/// Represents an encrypted connection between two nodes. <see cref="ClientConnection"/> is the side that connected, and <see cref="ServerConnection"/> is the side that accepted.
/// </summary>
/// <remarks>
/// Packets are authenticated, but the transport does not detect a datagram that is repeated or sent back to its sender by someone who can read the datagrams and send from the address of the peer, for example a relay.<br/>
/// A server ignores a copy of a request as long as it remembers the id of the request: while the client may resend it, and afterwards until 4,096 further requests of the connection have ended. Then the request can be executed again while the connection exists. Methods that change state should be idempotent or carry their own nonce.<br/>
/// On a bidirectional connection, a node can receive its own request as a request of the peer. Do not enable a service for the requests of the peer that the node itself calls on that connection, for example on the opposite side (<see cref="ClientConnection.PrepareBidirectionalConnection"/>).
/// </remarks>
public abstract class Connection : IDisposable
{
    private const int LowerRttLimit = 5_000; // 5ms
    private const int UpperRttLimit = 1_000_000; // 1000ms
    private const int MaxTaichi = 1 << 20;
    private const int DefaultRtt = 100_000; // 100ms
    private const int ResendMarginMics = 2_000_000; // 2s: a client resends a request until its next cleaning (1s interval), and the packet takes up to UpperRttLimit.
    private const int MaxAmbiguousAcks = 16; // How often in a row the acknowledgement of a resent gene ends the backoff.
    private const int MaxEarlyGenes = 32; // Genes that are kept until the first gene of their transmission arrives (a power of two).
    private const long EarlyGeneRetentionMics = 2_000_000; // 2s: the first gene is sent again within this time, and the others with it.
    private const int MaxLongDisposedRecords = 4_096; // Ended receive transmissions that a server keeps for the whole time in which the client may resend. It keeps more of them only for TransmissionDisposalMics.
    private const int MinEndedRequestIds = 64; // The first size of the memory of ended requests (a power of two).
    private const int MaxEndedRequestIds = 4_096; // The ids of ended requests that a server remembers after their records have been released (a power of two).
    internal const int EmbryoSize = 64;

    /// <summary>
    /// Specifies whether a connection may be reused or must be newly created.
    /// </summary>
    public enum ConnectMode
    {
        /// <summary>
        /// Returns an open or recently closed connection to the same endpoint and public key, or creates a connection if there is none.
        /// </summary>
        ReuseIfAvailable,

        /// <summary>
        /// Returns an existing connection as <see cref="ReuseIfAvailable"/> does, or <see langword="null"/> if there is none.
        /// </summary>
        ReuseOnly,

        /// <summary>
        /// Always creates a connection.
        /// </summary>
        NoReuse,
    }

    /// <summary>
    /// Identifies the lifecycle state of a connection.
    /// </summary>
    public enum State
    {
        /// <summary>
        /// The connection can be used.
        /// </summary>
        Open,

        /// <summary>
        /// The connection was closed by either side or after a period of inactivity. It may be opened again by <see cref="ConnectMode.ReuseIfAvailable"/>, or by a packet of the client on the server side.
        /// </summary>
        Closed,

        /// <summary>
        /// The connection was released and cannot be used anymore.
        /// </summary>
        Disposed,
    }

    #region FieldAndProperty

    /// <summary>
    /// Gets the options and keys of this node.
    /// </summary>
    public NetBase NetBase { get; }

    /// <summary>
    /// Gets the terminal that owns this connection.
    /// </summary>
    public NetTerminal NetTerminal => this.ConnectionTerminal.NetTerminal;

    internal ConnectionTerminal ConnectionTerminal { get; }

    internal PacketTerminal PacketTerminal { get; }

    /// <summary>
    /// Gets the identifier shared by both sides of the connection.
    /// </summary>
    public ulong ConnectionId { get; }

    /// <summary>
    /// Gets the last four hexadecimal digits of <see cref="ConnectionId"/>, used in logs.
    /// </summary>
    public string ConnectionIdText
        => ((ushort)this.ConnectionId).ToString("x4");

    /// <summary>
    /// Gets the address and public key of the connected node.
    /// </summary>
    /// <remarks>On a server connection this is the endpoint from which the client is seen and the encryption key the client uses, which is a temporary key when the client connects through relays.</remarks>
    public NetNode DestinationNode { get; }

    /// <summary>
    /// Gets the endpoint to which the packets of this connection are sent.
    /// </summary>
    public NetEndpoint DestinationEndpoint { get; internal set; }

    /// <summary>
    /// Gets the minimum number of relays for the connection.
    /// 0: Connection that does not require a relay.
    /// Above 0: Connection that requires the specified number of relays.
    /// Below 0: Relay connection corresponding to the (-n) th relay.
    /// </summary>
    public int MinimumNumberOfRelays { get; internal set; }

    /// <summary>
    /// Gets the limits of this connection. The server decides the initial values with <see cref="NetBase.DefaultAgreement"/>.
    /// </summary>
    /// <remarks>Treat this object as read-only. Use <see cref="INetServiceWithUpdateAgreement"/> to change the limits on both sides.</remarks>
    public ConnectionAgreement Agreement { get; private set; } = ConnectionAgreement.Default;

    /// <summary>
    /// Gets the current state of the connection.
    /// </summary>
    public State CurrentState
    {
        get => this.currentState;
        private set => this.currentState = value;
    }

    /// <summary>
    /// Gets a value indicating whether this is the client side (<see cref="ClientConnection"/>).
    /// </summary>
    public abstract bool IsClient { get; }

    /// <summary>
    /// Gets a value indicating whether this is the server side (<see cref="ServerConnection"/>).
    /// </summary>
    public abstract bool IsServer { get; }

    /// <summary>
    /// Gets a value indicating whether the connection is open and its terminal is running.
    /// </summary>
    public bool IsActive
        => this.NetTerminal.IsActive && this.CurrentState == State.Open;

    /// <summary>
    /// Gets a value indicating whether the state is <see cref="State.Open"/>.
    /// </summary>
    public bool IsOpen
        => this.CurrentState == State.Open;

    /// <summary>
    /// Gets a value indicating whether the state is <see cref="State.Closed"/>.
    /// </summary>
    public bool IsClosed
        => this.CurrentState == State.Closed;

    /// <summary>
    /// Gets a value indicating whether the state is <see cref="State.Disposed"/>.
    /// </summary>
    public bool IsDisposed
        => this.CurrentState == State.Disposed;

    /// <summary>
    /// Gets a value indicating whether the state is <see cref="State.Closed"/> or <see cref="State.Disposed"/>.
    /// </summary>
    public bool IsClosedOrDisposed
        => this.CurrentState == State.Closed || this.CurrentState == State.Disposed;

    /// <summary>
    /// Gets the smoothed round-trip time in microseconds.
    /// </summary>
    public int SmoothedRtt
        => this.smoothedRtt;

    /// <summary>
    /// Gets the shortest round-trip time in microseconds.
    /// </summary>
    public int MinimumRtt
        => this.minimumRtt == 0 ? this.smoothedRtt : this.minimumRtt;

    /// <summary>
    /// Gets the time in microseconds after a datagram was sent before which its acknowledgement cannot arrive: three quarters of the shortest round trip.<br/>
    /// 0 while the estimate is at its lower limit: the samples are limited to <see cref="LowerRttLimit"/>, so the round trip may be a fraction of it, and no acknowledgement is too early.
    /// </summary>
    internal int EarliestAckMics
    {
        get
        {
            var minimumRtt = this.MinimumRtt;
            return minimumRtt <= LowerRttLimit ? 0 : minimumRtt - (minimumRtt >> 2);
        }
    }

    /// <summary>
    /// Gets the most recent round-trip time in microseconds.
    /// </summary>
    public int LatestRtt
        => this.latestRtt;

    /// <summary>
    /// Gets the variation of the round-trip time in microseconds.
    /// </summary>
    public int RttVar
        => this.rttvar;

    /// <summary>
    /// Gets the round-trip time that is reported to the peer with the first gene of a transmission, in microseconds (0: not measured yet).<br/>
    /// The peer takes it as a sample, so the default value must not be reported as a measured one.
    /// </summary>
    internal int RttHint
    {
        get
        {
            using (this.rttLock.EnterScope())
            {// The first sample sets both values.
                return this.minimumRtt == 0 ? 0 : this.smoothedRtt;
            }
        }
    }

    // this.smoothedRtt + Math.Max(this.rttvar * 4, 1_000) + NetConstants.AckDelayMics; // 10ms

    /// <summary>
    /// Gets the time in microseconds after which an unacknowledged packet is sent again.
    /// </summary>
    public int RetransmissionTimeout
        => this.smoothedRtt + (this.smoothedRtt >> 2) + (this.rttvar << 2) + NetConstants.AckDelayMics;

    /// <summary>
    /// Gets the current retransmission interval in microseconds. It doubles while packets stay unacknowledged, up to one second.
    /// </summary>
    public int TaichiTimeout
        => this.GetTaichiTimeout(this.Taichi);

    /// <summary>
    /// Gets the number of data packets that were sent for the first time.
    /// </summary>
    public int SendCount
        => this.sendCount;

    /// <summary>
    /// Gets the number of data packets that were sent again.
    /// </summary>
    public int ResendCount
        => this.resendCount;

    /// <summary>
    /// Gets the ratio of first transmissions to all sent data packets; 1.0 means that nothing was sent again.
    /// </summary>
    public double DeliveryRatio
    {
        get
        {
            var total = this.sendCount + this.resendCount;
            return total == 0 ? 1.0d : (this.sendCount / (double)total);
        }
    }

    internal ILogger Logger { get; }

    internal int SendTransmissionsCount
        => this.sendTransmissions.Count;

    internal int ReceiveTransmissionsCount
        => this.receiveReceivedList.Count;

    /// <summary>
    /// Gets how long a transmission is kept without progress.
    /// </summary>
    internal long MaxIdleTransmissionMics
        => Math.Max(NetConstants.TransmissionTimeoutMics, Mics.FromTimeSpan(this.Agreement.TransmissionTimeout) + NetConstants.TransmissionTimeoutMarginMics);

    /// <summary>
    /// Gets a value indicating whether a request may still be in progress although no packet has been exchanged for a while.
    /// </summary>
    internal bool MayHaveRequestInProgress
        => this.IsServer || // A running request handler does not hold a transmission.
        this is ClientConnection { BidirectionalConnection: not null } ||
        this.SendTransmissionsCount > 0 ||
        this.ReceiveTransmissionsCount > 0;

    internal bool CloseIfTransmissionHasTimedOut()
    {
        if (this.LastEventMics + Mics.FromTimeSpan(this.Agreement.TransmissionTimeout) < Mics.FastSystem)
        {// Timeout
            this.ConnectionTerminal.CloseInternal(this, true);
            return true;
        }
        else
        {
            return false;
        }
    }

    internal long LastEventMics { get; set; } // When any packet, including an Ack, is received, it's updated to the latest time.

    internal bool Authenticated { get; private protected set; } // Whether an authenticated packet of the peer has been received. A client connection waits for another one after it was opened again.

    /// <summary>
    /// Gets a value indicating whether the peer has not sent a single packet for longer than the transmission timeout, although genes were sent to it.<br/>
    /// It may have lost the connection, for example because it was restarted. <see cref="LastEventMics"/> cannot tell this, because it is also updated by the local side.
    /// </summary>
    internal bool IsUnresponsive
        => this.GetSilentMics() > Mics.FromTimeSpan(this.Agreement.TransmissionTimeout);

    /// <summary>
    /// Gets a value indicating whether the peer has been silent for so long that it has certainly released the connection, even if it was only unreachable.
    /// </summary>
    internal bool IsForgottenByPeer
        => this.GetSilentMics() - NetConstants.ConnectionReleaseMarginMics > Math.Max(this.Agreement.MinimumConnectionRetentionMics, this.MaxIdleTransmissionMics);

    private long unansweredSinceMics; // When the first gene was sent after the last packet of the peer (0: the peer has answered).

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void MarkUnanswered(long currentMics)
    {// Called for every gene, so write only once.
        if (Volatile.Read(ref this.unansweredSinceMics) == 0)
        {
            Interlocked.CompareExchange(ref this.unansweredSinceMics, currentMics, 0);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void MarkAnswered()
    {
        if (Volatile.Read(ref this.unansweredSinceMics) != 0)
        {
            Volatile.Write(ref this.unansweredSinceMics, 0);
        }
    }

    private long GetSilentMics()
        => Volatile.Read(ref this.unansweredSinceMics) is var mics && mics == 0 ? 0 : Mics.FastSystem - mics;

    internal ICongestionControl? CongestionControl; // ConnectionTerminal.SyncSend
    internal UnorderedLinkedList<SendTransmission> SendList = new(); // lock (this.ConnectionTerminal.SyncSend)
    internal UnorderedLinkedList<Connection>.Node? SendNode; // lock (this.ConnectionTerminal.SyncSend), kept for reuse while it is not in a list (Node.List is null).

    internal bool UseIncomingRelay { get; set; }

    internal RelayKey CorrespondingRelayKey => this.UseIncomingRelay ? this.NetTerminal.IncomingCircuit.RelayKey : this.NetTerminal.OutgoingCircuit.RelayKey;

    #region Embryo

    private byte[] embryo = Array.Empty<byte>();
    private volatile State currentState;

    // public ulong ConnectionId => BitConverter.ToUInt64(this.embryo.AsSpan(0)); // Assigned in the constructor.

    /// <summary>
    /// Gets a value shared only by both sides of this connection. It is the same in both directions of a bidirectional connection.
    /// </summary>
    /// <remarks>
    /// To bind a signature to a connection, use <see cref="SignWithSalt{T}(T, SeedKey)"/> and <see cref="ValidateAndVerifyWithSalt{T}(T)"/>: they use this value for the requests of the client, and another one for the requests of the server on a bidirectional connection.<br/>
    /// A signature that is bound to this value by hand is valid in both directions, so the peer can present it as its own. On the opposite side of a bidirectional connection, it does not match these methods.
    /// </remarks>
    public ulong EmbryoSalt => BitConverter.ToUInt64(this.embryo.AsSpan(8));

    /// <summary>
    /// Gets a secret shared only by both sides of this connection. Do not disclose it.
    /// </summary>
    public ulong EmbryoSecret => BitConverter.ToUInt64(this.embryo.AsSpan(16));

    // public ulong EmbryoReserved => BitConverter.ToUInt64(this.embryo.AsSpan(24));

    /// <summary>
    /// Gets the opposite side of a bidirectional connection, or <see langword="null"/> if none is linked.
    /// </summary>
    internal Connection? OppositeConnection
        => this is ClientConnection client ? client.BidirectionalConnection : (this as ServerConnection)?.BidirectionalConnection;

    /// <summary>
    /// Gets the id of the last request of this direction: the last one that a client side has created, or that a server side has received (0: none).
    /// </summary>
    internal uint LastRequestId
    {
        get
        {
            // The locks: a request that is created or arrives while the connection is being closed is either counted here, or the closed connection does not accept it.
            if (this.IsServer)
            {
                using (this.receiveTransmissions.LockObject.EnterScope())
                {
                    return this.newestRequestId;
                }
            }

            using (this.sendTransmissions.LockObject.EnterScope())
            {
                return this.lastTransmissionId;
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether this connection carries the requests of the node that accepted the connection, which is the opposite direction of a bidirectional connection (<see cref="ClientConnection.PrepareBidirectionalConnection"/>, <see cref="ServerConnection.PrepareBidirectionalConnection"/>).<br/>
    /// A connection that is created from another one has the other direction. So a connection that was released and is created again from its opposite side has the direction of the first one, which the peer still uses.
    /// </summary>
    internal bool IsOppositeSide { get; }

    /// <summary>
    /// Gets the salt of the tokens that are signed for this connection.<br/>
    /// Both directions of a bidirectional connection share the embryo. With a single salt, the peer could send a token back, and it would be accepted as the token of the peer.<br/>
    /// So the opposite side uses a part of the embryo that nothing else uses. <see cref="EmbryoSalt"/> itself stays the same on every side, because the relays derive their nonces from it.
    /// </summary>
    internal ulong TokenSalt => this.IsOppositeSide ? BitConverter.ToUInt64(this.embryo.AsSpan(24)) : this.EmbryoSalt;

    /// <summary>
    /// Gets the encryption key of this connection. Do not disclose it.
    /// </summary>
    public ReadOnlySpan<byte> EmbryoKey => this.embryo.AsSpan(32, Aegis256.KeySize); // embryo[32..]

    #endregion

    private SendTransmission.GoshujinClass sendTransmissions = new(); // using (this.sendTransmissions.LockObject.EnterScope())
    private readonly Queue<TaskCompletionSource<SendTransmission?>> sendTransmissionWaiters = new(); // using (this.sendTransmissions.LockObject.EnterScope())
    private uint lastTransmissionId = RandomVault.Default.NextUInt32(); // using (this.sendTransmissions.LockObject.EnterScope())

    // ReceiveTransmissionCode, using (this.receiveTransmissions.LockObject.EnterScope())
    private ReceiveTransmission.GoshujinClass receiveTransmissions = new();
    private UnorderedLinkedList<ReceiveTransmission> receiveReceivedList = new();
    private UnorderedLinkedList<ReceiveTransmission> receiveDisposedList = new();
    private EarlyGene[]? earlyGenes; // Genes that arrived before the first gene of their transmission, which tells how to receive them. The oldest one is replaced.
    private int earlyGeneIndex; // The next place in earlyGenes.
    private int earlyGeneCount; // The number of genes in earlyGenes.
    private uint[]? endedRequestIds; // Server side: the ids of the requests whose records have been released. A copy of such a request is not handled again. The oldest id is replaced.
    private int endedRequestIndex; // The next place in endedRequestIds.
    private int endedRequestCount; // The number of ids in endedRequestIds.
    private uint newestRequestId; // Server side: the last request of the peer that has arrived, or 0.
    private uint closedRequestId; // The last request that has ended with a closing of the connection, or 0. Client side: the last one that was created before it was closed. Server side: the one that a close frame of the peer has named.

    // RTT
    private readonly Lock rttLock = new();
    private volatile int minimumRtt; // Minimum rtt (mics)
    private volatile int smoothedRtt; // Smoothed rtt (mics)
    private volatile int latestRtt; // Latest rtt (mics)
    private volatile int rttvar; // Rtt variation (mics)
    private int sendCount;
    private int resendCount;
    private int ambiguousAcks; // The acknowledgements of resent genes that ended the backoff since a gene that was sent once was acknowledged. MaxAmbiguousAcks: only a gene that was sent once ends it.
    private uint resentTransmissionId; // using (this.sendTransmissions.LockObject.EnterScope()), a burst of a single gene that was acknowledged after it was sent again.
    private uint respondedTransmissionId; // using (this.sendTransmissions.LockObject.EnterScope()), a request of a single gene that was sent again and whose response arrived before an acknowledgement.

    // Ack
    internal long AckMics; // using (AckBuffer.lockObject.EnterScope())
    internal Queue<AckBuffer.ReceiveTransmissionAndAckGene>? AckQueue; // using (AckBuffer.lockObject.EnterScope())
    internal bool AckRepeat; // using (AckBuffer.lockObject.EnterScope()), the waiting Ack frame reports a gene of a block or a stream, and it is sent once more.

    // Close
    private long closeFrameNumber; // The place of the last close frame among the frames that PacketTerminal sends.

    // Connection lost
    internal int Taichi = 1;

    #endregion

    private struct EarlyGene
    {
        public uint TransmissionId;
        public DataControl DataControl;
        public int DataPosition;
        public long ReceivedMics;
        public BytePool.RentedMemory Memory; // Rented while the place is in use.
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="Connection"/> class. Applications use <see cref="NetTerminal.Connect(NetNode, ConnectMode, int, EndpointResolution)"/> instead.
    /// </summary>
    /// <param name="packetTerminal">The terminal for control packets.</param>
    /// <param name="connectionTerminal">The terminal that manages connections.</param>
    /// <param name="connectionId">The connection id.</param>
    /// <param name="node">The connected node.</param>
    /// <param name="endPoint">The endpoint of the connected node.</param>
    public Connection(PacketTerminal packetTerminal, ConnectionTerminal connectionTerminal, ulong connectionId, NetNode node, NetEndpoint endPoint)
    {
        this.NetBase = connectionTerminal.NetBase;
        this.Logger = this.NetBase.LogService.GetLogger(this.GetType());
        this.PacketTerminal = packetTerminal;
        this.ConnectionTerminal = connectionTerminal;
        this.ConnectionId = connectionId;
        this.DestinationNode = node;
        this.DestinationEndpoint = endPoint;
        this.UseIncomingRelay = this.IsServer;

        this.smoothedRtt = DefaultRtt;
        this.minimumRtt = 0;
        this.UpdateLastEventMics();
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="Connection"/> class. It becomes the opposite side of an existing connection.
    /// </summary>
    /// <param name="connection">The existing connection.</param>
    public Connection(Connection connection)
        : this(connection.PacketTerminal, connection.ConnectionTerminal, connection.ConnectionId, connection.DestinationNode, connection.DestinationEndpoint)
    {
        this.Initialize(connection.Agreement, connection.embryo);
        this.IsOppositeSide = !connection.IsOppositeSide; // The other direction of the same connection: see TokenSalt.
        this.MinimumNumberOfRelays = connection.MinimumNumberOfRelays;
        this.UseIncomingRelay = connection.UseIncomingRelay;
        this.Authenticated = true;

        using (connection.rttLock.EnterScope())
        {// Both sides use the same path, so this side starts with the round-trip time that the existing side has measured.
            this.minimumRtt = connection.minimumRtt;
            this.smoothedRtt = connection.smoothedRtt;
            this.latestRtt = connection.latestRtt;
            this.rttvar = connection.rttvar;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void UpdateAckedNode(SendTransmission sendTransmission)
    {// lock (Connection.sendTransmissions.SyncObject)
        sendTransmission.AckedMics = Mics.FastSystem;
        this.sendTransmissions.AckedListChain.AddLast(sendTransmission); // Moves the transmission to the end if it is already linked.
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ChangeStateInternal(State state)
    {// lock (this.clientConnections.SyncObject) or lock (this.serverConnections.SyncObject)
        if (this.CurrentState == state)
        {
            if (this.CurrentState == State.Open)
            {
                this.UpdateLastEventMics();
            }

            return;
        }

        this.CurrentState = state;
        if (state != State.Disposed)
        {// The release of one side does not keep the opposite side any longer.
            this.UpdateLastEventMics();
        }

        if (state == State.Open && this is not ClientConnection { IsReverse: false })
        {// Reopened by a packet of the peer, or as the opposite side of its connection: the silence before does not count.
            // Connect() keeps the mark, because it does not know whether the peer is there. Otherwise a client that gives up early and connects again would never leave a lost connection.
            this.MarkAnswered();
        }

        this.OnStateChanged();
    }

    /// <summary>
    /// Signs a token so that it is valid only on this connection and in its direction: another node cannot replay it, and on a bidirectional connection the peer cannot present it as its own.
    /// </summary>
    /// <typeparam name="T">The type of the token, such as <see cref="AuthenticationToken"/> or <see cref="CertificateToken{T}"/>.</typeparam>
    /// <param name="value">The token to sign. Its salt and signature are set.</param>
    /// <param name="seedKey">The key that signs the token. It must be a signature key.</param>
    /// <remarks>
    /// Sign the token with the connection that sends it. The receiver verifies it with <see cref="ValidateAndVerifyWithSalt{T}(T)"/> of the connection that received it.<br/>
    /// On a bidirectional connection, the requests of the client and the requests of the server are two directions, and a token for one of them is not valid in the other. The server signs its token with the connection returned by <see cref="ServerConnection.PrepareBidirectionalConnection"/>.<br/>
    /// The token is bound to the direction, not to the sender: both ends of the direction accept it, also the one that signed it.
    /// </remarks>
    public void SignWithSalt<T>(T value, SeedKey seedKey)
        where T : ITinyhandSerializable<T>, ISignAndVerify
    {
        NetHelper.Sign(seedKey, value, this);
    }

    /// <summary>
    /// Verifies the content and signature of a token, and that it was signed for this connection and its direction by <see cref="SignWithSalt{T}(T, SeedKey)"/>.
    /// </summary>
    /// <typeparam name="T">The type of the token.</typeparam>
    /// <param name="value">The token to verify.</param>
    /// <returns><see langword="true"/> if the token is valid. Compare its public key with the expected key in addition.</returns>
    public bool ValidateAndVerifyWithSalt<T>(T value)
        where T : ITinyhandSerializable<T>, ISignAndVerify
    {
        return NetHelper.ValidateAndVerify(value, this);
    }

    /// <summary>
    /// Closes the connection regardless of its open reference count.
    /// </summary>
    internal void CloseInternal()
        => this.ConnectionTerminal.CloseInternal(this, true);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int GetTaichiTimeout(int taichi)
    {// The interval stops growing at MaxRetransmissionBackoffMics unless the timeout itself is longer.
        var timeout = this.RetransmissionTimeout;
        return (int)Math.Min((long)timeout * taichi, Math.Max(timeout, NetConstants.MaxRetransmissionBackoffMics));
    }

    /// <summary>
    /// Ends the backoff when a gene has been acknowledged.<br/>
    /// A gene that was sent once shows that the timeout is long enough for the round trip.<br/>
    /// The acknowledgement of a resent gene may belong to an earlier datagram (Karn's algorithm), so it ends the backoff only if it arrives when the last datagram can be acknowledged,
    /// and only <see cref="MaxAmbiguousAcks"/> times in a row. Otherwise heavy loss, where few genes arrive at the first attempt, would keep the longest interval.
    /// </summary>
    /// <param name="sendCount">The number of datagrams that were sent for the gene.</param>
    /// <param name="sentMics">When the last datagram was sent.</param>
    /// <param name="timed">Whether the arrival tells the round-trip time: <see langword="false"/> for a response, which includes the time of the handler.</param>
    internal void ProcessAcknowledged(int sendCount, long sentMics, bool timed)
    {
        if (sendCount <= 1)
        {
            if (sendCount == 1)
            {
                this.ambiguousAcks = 0;
                this.ResetTaichi();
            }

            return;
        }

        var elapsedMics = Mics.FastSystem - sentMics;
        if (elapsedMics < this.EarliestAckMics)
        {// Too early for the last datagram: an earlier one was acknowledged, which was sent again although it had arrived.
            if (timed)
            {
                this.ambiguousAcks = MaxAmbiguousAcks;
            }
        }
        else if (timed && elapsedMics >= this.RetransmissionTimeout)
        {// Whichever datagram was acknowledged, its round trip took longer than the timeout.
            this.ambiguousAcks = MaxAmbiguousAcks;
        }
        else if (this.ambiguousAcks < MaxAmbiguousAcks)
        {
            this.ambiguousAcks++;
            this.ResetTaichi();
        }
    }

    /// <summary>
    /// Reports that a gene was sent again although the first datagram had arrived: the timeout is shorter than the round-trip time.
    /// </summary>
    internal void ProcessSpuriousRetransmission()
    {
        this.ambiguousAcks = MaxAmbiguousAcks;
    }

    // The backoff ends when the path is known to work: see ProcessAcknowledged().
    internal void ResetTaichi()
    {
        if (Volatile.Read(ref this.Taichi) != 1)
        {
            Interlocked.Exchange(ref this.Taichi, 1);
        }
    }

    internal void DoubleTaichi()
    {
        int current;
        do
        {
            current = Volatile.Read(ref this.Taichi);
        }
        while (Interlocked.CompareExchange(ref this.Taichi, Math.Min(current * 2, MaxTaichi), current) != current);
    }

    internal int GetNextTaichi(int taichi)
    {// Doubles the backoff of a single gene and raises the shared one to it. Doubling the shared one instead would multiply it by the number of requests in flight.
        while (true)
        {
            var current = Volatile.Read(ref this.Taichi);
            if (current < taichi)
            {// The shared one was reset in the meantime. The path works, so the gene starts over.
                return current;
            }

            var next = Math.Min(taichi * 2, MaxTaichi);
            if (current >= next || Interlocked.CompareExchange(ref this.Taichi, next, current) == current)
            {
                return next;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal virtual void UpdateLastEventMics()
    {
        this.LastEventMics = Mics.FastSystem;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ICongestionControl GetCongestionControl()
    {
        return this.CongestionControl is null ? this.ConnectionTerminal.NoCongestionControl : this.CongestionControl;
    }

    internal void CreateCongestionControl()
    {
        while (true)
        {
            if (this.CongestionControl is not null)
            {
                return;
            }

            var congestionControl = new CubicCongestionControl(this);
            if (Interlocked.CompareExchange(ref this.CongestionControl, congestionControl, null) == null)
            {
                lock (this.ConnectionTerminal.CongestionControlList)
                {
                    this.ConnectionTerminal.CongestionControlList.AddLast(congestionControl);
                }

                return;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void AddSend(SendTransmission transmission)
    {
        var list = this.ConnectionTerminal.SendList;
        using (this.ConnectionTerminal.LockSend.EnterScope())
        {
            if (this.SendNode is null)
            {
                this.SendNode = list.AddLast(this);
            }
            else if (this.SendNode.List is null)
            {// Removed when there was nothing to send.
                list.AddLast(this.SendNode);
            }

            if (transmission.SendNode is null)
            {
                transmission.SendNode = this.SendList.AddLast(transmission);
            }
            else if (transmission.SendNode.List is null)
            {
                this.SendList.AddLast(transmission.SendNode);
            }
        }
    }

    internal SendTransmission? TryCreateSendTransmission()
    {
        if (!this.IsActive)
        {
            return default;
        }

        using (this.sendTransmissions.LockObject.EnterScope())
        {
            return this.TryCreateSendTransmissionInternal();
        }
    }

    internal SendTransmission? TryCreateSendTransmission(uint transmissionId)
    {
        using (this.sendTransmissions.LockObject.EnterScope())
        {
            if (this.IsClosedOrDisposed)
            {
                return default;
            }

            /* To maintain consistency with the number of SendTransmission on the client side, limit the number of ReceiveTransmission in ProcessReceive_FirstGene().
            if (this.NumberOfSendTransmissions >= this.Agreement.MaxTransmissions)
            {
                return default;
            }*/

            if (transmissionId == 0 || this.sendTransmissions.TransmissionIdChain.ContainsKey(transmissionId))
            {
                return default;
            }

            var sendTransmission = new SendTransmission(this, transmissionId);
            sendTransmission.Goshujin = this.sendTransmissions;
            return sendTransmission;
        }
    }

    internal async ValueTask<SendTransmissionAndTimeout> TryCreateSendTransmission(TimeSpan timeout, CancellationToken cancellationToken)
    {// Waits in order of arrival while all transmissions are in use. Without a transmission, the result tells the reason: timeout, cancellation, or closure.
        if (cancellationToken.IsCancellationRequested)
        {
            return new(NetResult.Canceled);
        }
        else if (!this.IsActive)
        {
            return new(NetResult.Closed);
        }
        else if (timeout < TimeSpan.Zero)
        {
            return new(NetResult.NoTransmission);
        }

        TaskCompletionSource<SendTransmission?> waiter;
        using (this.sendTransmissions.LockObject.EnterScope())
        {
            if (this.IsClosedOrDisposed)
            {
                return new(NetResult.Closed);
            }

            if (this.TryCreateSendTransmissionInternal() is { } sendTransmission)
            {
                return new(sendTransmission, timeout);
            }

            waiter = new(TaskCreationOptions.RunContinuationsAsynchronously);
            this.sendTransmissionWaiters.Enqueue(waiter);
        }

        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            var interval = NetHelper.GetWaitInterval(started, timeout);
            if (interval > TimeSpan.Zero)
            {
                await ((Task)waiter.Task).WaitAsync(interval, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            var result = NetResult.Closed; // A closing has ended the wait. The connection may be open again.
            using (this.sendTransmissions.LockObject.EnterScope())
            {
                this.AssignSendTransmissions(); // The agreement may have been updated to permit more transmissions.
                if (!waiter.Task.IsCompleted)
                {
                    if (interval > TimeSpan.Zero && this.IsActive && !cancellationToken.IsCancellationRequested)
                    {
                        continue;
                    }

                    waiter.SetResult(default); // Abandon the place in the queue.
                    if (this.IsActive)
                    {// All transmissions stayed in use.
                        result = NetResult.NoTransmission;
                    }
                }
            }

            if (waiter.Task.Result is not { } assigned)
            {
                return new(cancellationToken.IsCancellationRequested ? NetResult.Canceled : result);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                assigned.Dispose();
                return new(NetResult.Canceled);
            }

            var remaining = timeout - Stopwatch.GetElapsedTime(started);
            return new(assigned, remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
        }
    }

    internal void CleanTransmission()
    {
        if (this.sendTransmissions.Count > 0)
        {
            using (this.sendTransmissions.LockObject.EnterScope())
            {
                this.CleanSendTransmission();
            }
        }

        if (this.receiveTransmissions.Count > 0)
        {
            using (this.receiveTransmissions.LockObject.EnterScope())
            {
                this.CleanReceiveTransmission();
            }
        }

        if (this.earlyGenes is not null)
        {
            using (this.receiveTransmissions.LockObject.EnterScope())
            {
                this.ReleaseEarlyGenes(Mics.FastSystem - EarlyGeneRetentionMics);
                if (this.earlyGeneCount == 0)
                {// No gene waits. Most connections never need the array again, and it is created anew when a gene arrives early.
                    this.earlyGenes = default;
                    this.earlyGeneIndex = 0;
                }
            }
        }
    }

    internal void CleanSendTransmission()
    {// using (this.sendTransmissions.LockObject.EnterScope())
        // Release send transmissions that have elapsed a certain time since the last ack.
        // AckedListChain is ordered from the least recently acknowledged transmission (UpdateAckedNode moves it to the end).
        var currentMics = Mics.FastSystem;
        var timeoutMics = this.MaxIdleTransmissionMics;
        while (this.sendTransmissions.AckedListChain.First is { } transmission)
        {
            if (currentMics < transmission.AckedMics + timeoutMics)
            {
                break;
            }

            transmission.DisposeTransmission();
            transmission.Goshujin = null; // Removes the transmission from every chain, including AckedListChain.
        }

        this.AssignSendTransmissions();
    }

    internal void CleanReceiveTransmission()
        => this.CleanReceiveTransmission(this.MaxIdleTransmissionMics, 0);

    private void CleanReceiveTransmission(long timeoutMics, int maxRemaining)
    {// using (this.receiveTransmissions.LockObject.EnterScope())
        Debug.Assert(this.receiveTransmissions.Count == (this.receiveReceivedList.Count + this.receiveDisposedList.Count));

        // Release receive transmissions that have elapsed a certain time after being disposed.
        // A server would handle a resent request again once its record is gone, so it keeps the record as long as the client may resend.
        var currentMics = Mics.FastSystem;
        var longDisposalMics = this.IsServer ? this.MaxIdleTransmissionMics + ResendMarginMics : NetConstants.TransmissionDisposalMics;
        while (this.receiveDisposedList.First is { } node)
        {
            var transmission = node.Value;
            var disposalMics = this.receiveDisposedList.Count > MaxLongDisposedRecords ? NetConstants.TransmissionDisposalMics : longDisposalMics; // A long timeout and many requests must not fill the memory.
            if (currentMics < transmission.ReceivedOrDisposedMics + disposalMics)
            {
                break;
            }

            node.List?.Remove(node);
            transmission.ReceivedOrDisposedNode = null;
            transmission.Goshujin = null;
            if (this.IsServer)
            {// The client does not resend anymore, but a copy of a datagram can still arrive. Without the record, it would start the request again.
                this.RememberEndedRequest(transmission.TransmissionId);
            }
        }

        // Release receive transmissions that have elapsed a certain time since the last data reception.
        // A server does not remember their ids: the requests are incomplete, and a slow client may still send them.
        while (this.receiveReceivedList.Count > maxRemaining && this.receiveReceivedList.First is { } node)
        {
            var transmission = node.Value;
            if (currentMics < transmission.ReceivedOrDisposedMics + timeoutMics)
            {
                break;
            }

            if (!transmission.HasExpired(currentMics, timeoutMics))
            {// Check it again after another timeout.
                transmission.ReceivedOrDisposedMics = currentMics;
                this.receiveReceivedList.MoveToLast(node);
                continue;
            }

            this.ReleaseIdleReceiver(node);
        }
    }

    private void ReleaseIdleReceiver(UnorderedLinkedList<ReceiveTransmission>.Node node)
    {// using (this.receiveTransmissions.LockObject.EnterScope())
        var transmission = node.Value;
        this.receiveReceivedList.Remove(node);
        transmission.DisposeTransmission(NetResult.Timeout);
        transmission.ReceivedOrDisposedNode = null;
        transmission.Goshujin = null;
    }

    private bool ReleaseAbandonedRequest()
    {// using (this.receiveTransmissions.LockObject.EnterScope())
        // Only called when the number of transmissions has reached the maximum, and the client has certainly abandoned some of the requests. It does not tell which ones.
        // A block is sent without pauses, and a gene that is not acknowledged is sent again after this interval at the latest (GetTaichiTimeout). A stream can pause for longer.
        var intervalMics = Math.Max(this.RetransmissionTimeout, NetConstants.MaxRetransmissionBackoffMics);
        var limitMics = Mics.FastSystem - (2L * intervalMics);
        var blocks = 0;
        for (var node = this.receiveReceivedList.First; node is not null; node = node.Next)
        {// From the one that has been idle the longest.
            if (node.Value.Mode is NetTransmissionMode.Burst or NetTransmissionMode.Block)
            {
                if (node.Value.ReceivedOrDisposedMics < limitMics)
                {
                    this.ReleaseIdleReceiver(node);
                    return true;
                }

                blocks++;
            }
        }

        if (blocks >= this.Agreement.MaxTransmissions)
        {// One of the blocks is abandoned, and makes room soon. A stream that pauses is not released instead.
            return false;
        }

        var count = this.receiveReceivedList.Count;
        this.CleanReceiveTransmission(NetConstants.TransmissionTimeoutMics, count - 1);
        return this.receiveReceivedList.Count < count;
    }

    internal ReceiveTransmission? TryCreateReceiveTransmission(uint transmissionId, TaskCompletionSource<NetResponse>? receivedTcs, IResponseChannelInternal? netUnion = default, SendTransmission? requestStream = default)
    {
        transmissionId += this.ConnectionTerminal.ReceiveTransmissionGap;

        using (this.receiveTransmissions.LockObject.EnterScope())
        {
            this.CleanReceiveTransmission();

            if (this.IsClosedOrDisposed)
            {
                return default;
            }

            if (this.receiveTransmissions.TransmissionIdChain.TryGetValue(transmissionId, out var receiveTransmission))
            {
                return default;
            }

            receiveTransmission = new ReceiveTransmission(this, transmissionId, receivedTcs, netUnion) { RequestStream = requestStream, };
            receiveTransmission.ReceivedOrDisposedMics = Mics.FastSystem;
            receiveTransmission.ReceivedOrDisposedNode = this.receiveReceivedList.AddLast(receiveTransmission);
            receiveTransmission.Goshujin = this.receiveTransmissions;
            return receiveTransmission;
        }
    }

    /*internal ReceiveTransmission? TryCreateOrReuseReceiveTransmission(uint transmissionId, TaskCompletionSource<NetResponse>? receivedTcs)
    {
        transmissionId += this.ConnectionTerminal.ReceiveTransmissionGap;

        using (this.receiveTransmissions.LockObject.EnterScope())
        {
            // this.CleanReceiveTransmission();

            if (this.IsClosedOrDisposed)
            {
                return default;
            }

            if (this.receiveTransmissions.TransmissionIdChain.TryGetValue(transmissionId, out var receiveTransmission))
            {
                if (receiveTransmission.Mode == NetTransmissionMode.Initial)
                {
                    receiveTransmission.Reset(receivedTcs);
                    return receiveTransmission;
                }
                else if (receiveTransmission.Mode == NetTransmissionMode.Disposed)
                {
                    receiveTransmission.ReceivedOrDisposedMics = Mics.FastSystem;
                    if (receiveTransmission.ReceivedOrDisposedNode is { } node)
                    {
                        node.List.Remove(node);
                    }

                    receiveTransmission.ReceivedOrDisposedNode = this.receiveReceivedList.AddLast(receiveTransmission);
                    receiveTransmission.Reset(receivedTcs);
                    return receiveTransmission;
                }
                else
                {
                    return default;
                }
            }

            receiveTransmission = new ReceiveTransmission(this, transmissionId, receivedTcs);
            receiveTransmission.ReceivedOrDisposedMics = Mics.FastSystem;
            receiveTransmission.ReceivedOrDisposedNode = this.receiveReceivedList.AddLast(receiveTransmission);
            receiveTransmission.Goshujin = this.receiveTransmissions;
            return receiveTransmission;
        }
    }*/

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool RemoveTransmission(SendTransmission transmission)
    {
        using (this.sendTransmissions.LockObject.EnterScope())
        {
            if (transmission.Goshujin == this.sendTransmissions)
            {
                transmission.Goshujin = null;
                this.AssignSendTransmissions();
                return true;
            }
            else
            {
                return false;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool RemoveTransmission(ReceiveTransmission transmission)
    {
        using (this.receiveTransmissions.LockObject.EnterScope())
        {
            if (transmission.Goshujin == this.receiveTransmissions)
            {
                transmission.ReceivedOrDisposedMics = Mics.FastSystem; // Disposed mics
                if (transmission.ReceivedOrDisposedNode is { } node)
                {
                    if (node.List == this.receiveReceivedList)
                    {// ReceivedList -> DisposedList
                        this.receiveReceivedList.Remove(node);
                        this.receiveDisposedList.AddLast(node);
                    }
                    else
                    {// -> DisposedList
                        // transmission.ReceivedOrDisposedNode = this.receiveDisposedList.AddLast(transmission);
                        if (node.List == this.receiveDisposedList)
                        {// Disposed again: the time was updated, and the cleaning relies on the order of the list.
                            this.receiveDisposedList.MoveToLast(node);
                        }
                    }
                }

                // transmission.Goshujin = null; // Delay the release to return ACK even after the receive transmission has ended.
                return true;
            }
            else
            {
                return false;
            }
        }
    }

    internal void Initialize(ConnectionAgreement agreement, byte[] embryo)
    {
        this.Agreement = agreement;
        this.embryo = embryo;
    }

    internal void AddRtt(int rttMics)
    {
        using var scope = this.rttLock.EnterScope();
        if (rttMics < LowerRttLimit)
        {
            rttMics = LowerRttLimit;
        }
        else if (rttMics > UpperRttLimit)
        {
            rttMics = UpperRttLimit;
        }

        this.latestRtt = rttMics;
        if (this.minimumRtt == 0)
        {// Initial
            this.minimumRtt = rttMics;
            this.smoothedRtt = rttMics;
            this.rttvar = rttMics >> 1;
        }
        else
        {// Update
            if (this.minimumRtt > rttMics)
            {// minRtt is greater then the latest rtt.
                this.minimumRtt = rttMics;
            }

            var adjustedRtt = rttMics; // - ackDelay
            this.smoothedRtt = ((this.smoothedRtt * 7) >> 3) + (adjustedRtt >> 3);
            var rttvarSample = Math.Abs(this.smoothedRtt - adjustedRtt);
            this.rttvar = ((this.rttvar * 3) >> 2) + (rttvarSample >> 2);
        }
    }

    internal void AddAckFrameRtt(int maxRttMics)
    {// The samples of an Ack frame are spread over the ack delay, and adding them one by one erases the variation.
        // Keep the retransmission timeout above the longest wait of the frame, so that a frame that is a little late does not start a round of retransmissions.
        using var scope = this.rttLock.EnterScope();
        var deviation = (Math.Min(maxRttMics, UpperRttLimit) - this.smoothedRtt) >> 2;
        if (this.rttvar < deviation)
        {
            this.rttvar = deviation;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void IncrementResendCount()
    {
        this.resendCount++; // Not thread-safe, though it doesn't matter.
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void IncrementSendCount()
    {
        this.sendCount++; // Not thread-safe, though it doesn't matter.
    }

    internal void SendPriorityFrame(scoped Span<byte> frame)
    {// Close, Ack, Knock
        if (!this.CreatePacket(frame, out var rentArray))
        {
            return;
        }

        if (this.MinimumNumberOfRelays == 0)
        {// Direct: the same endpoint as the genes and the deferred acks. Resolving DestinationNode.Address again allocates an IPEndPoint and an IPAddress for every frame.
            this.PacketTerminal.SendPacketWithoutRelay(this.DestinationEndpoint, rentArray, default, false);
            return;
        }

        // Resolve to the address family of DestinationEndpoint. PreferIpv6 could pick the other family, and the peer drops protected packets from an unexpected endpoint.
        var endpointResolution = this.DestinationEndpoint.EndPoint?.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? EndpointResolution.Ipv6 : EndpointResolution.Ipv4;
        this.PacketTerminal.SendPacket(new NetAddress(this.DestinationEndpoint), rentArray, default, this.MinimumNumberOfRelays, endpointResolution, this.UseIncomingRelay);
    }

    internal void SendCloseFrame(ClosedRequests closed)
    {// CloseFrameCode
        // this.SendPriorityFrame([]); // Close 1 (Obsolete)

        Span<byte> frame = stackalloc byte[CloseFrame.Length]; // Close 2
        var span = frame;
        BitConverter.TryWriteBytes(span, (ushort)FrameType.Close);
        span = span.Slice(sizeof(ushort));
        BitConverter.TryWriteBytes(span, closed.Created);
        span = span.Slice(sizeof(uint));
        BitConverter.TryWriteBytes(span, closed.Received);
        this.SendPriorityFrame(frame);
        Volatile.Write(ref this.closeFrameNumber, this.PacketTerminal.LastFrameNumber);
    }

    internal void SendKnockFrame(uint transmissionId)
    {// KnockFrameCode
        Span<byte> frame = stackalloc byte[KnockFrame.Length];
        var span = frame;
        BitConverter.TryWriteBytes(span, (ushort)FrameType.Knock);
        span = span.Slice(sizeof(ushort));
        BitConverter.TryWriteBytes(span, transmissionId);
        this.SendPriorityFrame(frame);
    }

    internal ProcessSendResult ProcessSingleSend(NetSender netSender)
    {// lock (this.ConnectionTerminal.SyncSend)
        if (this.IsClosedOrDisposed)
        {// Connection closed
            return ProcessSendResult.Complete;
        }

        var node = this.SendList.First;
        if (node is null)
        {// No transmission to send
            return ProcessSendResult.Complete;
        }

        var transmission = node.Value;
        Debug.Assert(transmission.SendNode == node);

        if (this.LastEventMics + Mics.FromTimeSpan(this.Agreement.TransmissionTimeout) < Mics.FastSystem)
        {// Timeout
            this.ConnectionTerminal.CloseInternal(this, true);
            return ProcessSendResult.Complete;
        }

        if (!this.PacketTerminal.IsFrameSent(Volatile.Read(ref this.closeFrameNumber)))
        {// The connection was opened again while its close frame waits behind other frames. A gene that is sent before it would end with the closing.
            return ProcessSendResult.Congested;
        }

        var congestionControl = this.GetCongestionControl();
        if (congestionControl.IsCongested)
        {// If in a congested state, return ProcessSendResult.Congestion.
            return ProcessSendResult.Congested;
        }

        var result = transmission.ProcessSingleSend(netSender);
        if (result == ProcessSendResult.Complete)
        {// Delete the node if there is no gene to send.
            this.SendList.Remove(node);
        }
        else if (result == ProcessSendResult.Remaining)
        {// If there are remaining genes, move it to the end.
            this.SendList.MoveToLast(node);
        }

        return this.SendList.Count == 0 ? ProcessSendResult.Complete : ProcessSendResult.Remaining;
    }

    internal void ProcessReceive(BytePool.RentedMemory toBeShared)
    {// Checked: the source endpoint, toBeShared.Length
        if (this.CurrentState == State.Disposed)
        {
            return;
        }

        // PacketHeaderCode
        var span = toBeShared.Span.Slice(RelayHeader.RelayIdLength); // SourceRelayId/DestinationRelayId
        var salt4 = BitConverter.ToUInt32(span); // Salt
        span = span.Slice(sizeof(uint));

        var packetType = (PacketType)BitConverter.ToUInt16(span); // PacketType
        span = span.Slice(10);

        // span: frame
        if (span.Length == 0)
        {// Close 1 (Obsolete)
            // this.ConnectionTerminal.CloseInternal(this, false);
            return;
        }

        if (packetType == PacketType.Protected || packetType == PacketType.ProtectedResponse)
        {// ProtectedPacketCode
            if (span.Length < sizeof(ulong))
            {
                return;
            }

            var nonce8 = BitConverter.ToUInt64(span); // Nonce
            span = span.Slice(8);
            if (!this.TryDecrypt(salt4, nonce8, span, PacketPool.MaxPacketSize - PacketHeader.Length, out var written))
            {
                return;
            }

            this.MarkAnswered();
            this.OppositeConnection?.MarkAnswered(); // The peer keeps and releases both sides of a bidirectional connection together.
            if (!this.Authenticated)
            {
                this.Authenticated = true;
                (this as ServerConnection)?.ConfirmSourceNode(); // The node of the connect packet is recorded only now, when its sender has proven the key.
            }

            if (written < 2)
            {
                return;
            }

            var rentMemory = toBeShared.Slice(PacketHeader.Length + ProtectedPacket.Length + 2, written - 2);
            var frameType = (FrameType)BitConverter.ToUInt16(span); // FrameType
            if (frameType != FrameType.Close &&
                this.CurrentState == State.Closed &&
                this is ServerConnection serverConnection)
            {// The packet is authenticated, so the closed server connection can be reopened.
                if (!this.BelongsToOpenRequest(frameType, rentMemory.Span))
                {// The network has delivered the frame after the close frame, or it acknowledges a response, which has ended with the connection.
                    return;
                }

                this.ConnectionTerminal.ReopenServerConnection(serverConnection);
            }

            if (frameType == FrameType.Close)
            {// Close 2
                this.ProcessReceive_Close(rentMemory.Span);
            }
            else if (frameType == FrameType.Ack)
            {// Ack
                this.ProcessReceive_Ack(rentMemory);
            }
            else if (frameType == FrameType.FirstGene)
            {// FirstGene
                this.ProcessReceive_FirstGene(rentMemory);
            }
            else if (frameType == FrameType.FollowingGene)
            {// FollowingGene
                this.ProcessReceive_FollowingGene(rentMemory);
            }
            else if (frameType == FrameType.Knock)
            {// Knock
                this.ProcessReceive_Knock(rentMemory);
            }
            else if (frameType == FrameType.KnockResponse)
            {// KnockResponse
                this.ProcessReceive_KnockResponse(rentMemory);
            }
        }
    }

    private void ProcessReceive_Close(ReadOnlySpan<byte> span)
    {// CloseFrameCode
        ClosedRequests closed = default; // The versions up to 0.65.0 do not name the requests.
        if (span.Length >= CloseFrame.Length - sizeof(ushort))
        {// The requests that the peer has created are those that this node receives.
            closed = new(Created: BitConverter.ToUInt32(span.Slice(sizeof(uint))), Received: BitConverter.ToUInt32(span));
        }

        if (this.IsServer != this.IsOppositeSide)
        {// This node has accepted the connection. The other one can open it again for a while after each closing, so both sides are kept from now on, also if they were closed before.
            this.UpdateLastEventMics();
        }

        this.ConnectionTerminal.CloseInternal(this, false, closedByPeer: closed);
    }

    /// <summary>
    /// Determines whether the connection has been opened again since a closing of the peer that is reported late. The requests that the closing has ended then end here, and the connection stays open.
    /// </summary>
    /// <param name="closed">The requests that the closing of the peer has ended.</param>
    /// <returns><see langword="true"/> if the closing does not concern the connection anymore.</returns>
    internal bool IsOpenedAgainSince(ClosedRequests closed)
    {// lock (this.clientConnections.SyncObject) or lock (this.serverConnections.SyncObject): both sides are linked under one of them.
        var opposite = this.OppositeConnection;
        var clientSide = this as ClientConnection ?? opposite as ClientConnection;
        var serverSide = this as ServerConnection ?? opposite as ServerConnection;
        if ((serverSide is null || !serverSide.IsClosedByPeerBeforeRequest(closed.Received)) &&
            (clientSide is null || !clientSide.IsOpenedAgainAfter(closed.Created)))
        {
            return false;
        }

        serverSide?.CloseEarlierTransmissions(closed.Received);
        clientSide?.CloseEarlierTransmissions(closed.Created);
        return true;
    }

    /// <summary>
    /// Server side: determines whether a request has arrived that the peer has created after it had closed the connection.
    /// </summary>
    /// <param name="lastRequestId">The last request that has ended with the closing, or 0 if the peer had no client side.</param>
    /// <returns><see langword="true"/> if the peer has opened the connection again.</returns>
    private bool IsClosedByPeerBeforeRequest(uint lastRequestId)
    {
        using (this.receiveTransmissions.LockObject.EnterScope())
        {
            if (lastRequestId == 0)
            {// The peer has created its client side after the closing, and with it every request.
                return this.newestRequestId != 0;
            }

            if (!TransmissionSequence.IsUpTo(lastRequestId, this.closedRequestId))
            {
                Volatile.Write(ref this.closedRequestId, lastRequestId);
            }

            return TransmissionSequence.IsAfter(this.newestRequestId, lastRequestId);
        }
    }

    /// <summary>
    /// Determines whether a frame that arrives at a closed server connection belongs to a request that the closing has not ended.
    /// </summary>
    /// <param name="frameType">The type of the frame.</param>
    /// <param name="span">The content of the frame.</param>
    /// <returns><see langword="true"/> if the frame opens the connection again.</returns>
    private bool BelongsToOpenRequest(FrameType frameType, ReadOnlySpan<byte> span)
    {
        // FirstGeneFrameCode, FollowingGeneFrameCode, KnockFrameCode
        var position = frameType == FrameType.FirstGene ? sizeof(ushort) : 0; // TransmissionMode
        if (frameType is not (FrameType.FirstGene or FrameType.FollowingGene or FrameType.Knock) ||
            span.Length < position + sizeof(uint))
        {
            return false;
        }

        return !this.HasClosedSince(BitConverter.ToUInt32(span.Slice(position)));
    }

    /// <summary>
    /// Determines whether a request has ended with a closing of the connection.
    /// </summary>
    /// <param name="transmissionId">The id of the request.</param>
    /// <returns><see langword="true"/> if the connection was closed after the request had been created.</returns>
    private protected bool HasClosedSince(uint transmissionId)
        => TransmissionSequence.IsUpTo(transmissionId, Volatile.Read(ref this.closedRequestId));

    private void UpdateNewestRequest(uint transmissionId)
    {// using (this.receiveTransmissions.LockObject.EnterScope())
        if (!TransmissionSequence.IsUpTo(transmissionId, this.newestRequestId))
        {
            Volatile.Write(ref this.newestRequestId, transmissionId);
        }
    }

    internal void ProcessReceive_Ack(BytePool.RentedMemory toBeShared)
    {// uint TransmissionId, ushort NumberOfPairs, { int StartGene, int EndGene } x pairs
        var span = toBeShared.Span;
        using (this.sendTransmissions.LockObject.EnterScope())
        {
            while (span.Length >= 8)
            {
                var maxReceivePosition = BitConverter.ToInt32(span);
                span = span.Slice(sizeof(int));
                var transmissionId = BitConverter.ToUInt32(span);
                span = span.Slice(sizeof(uint));

                if (maxReceivePosition < 0)
                {// Burst (Complete)
                    if (this.sendTransmissions.TransmissionIdChain.TryGetValue(transmissionId, out var transmission))
                    {
                        this.UpdateAckedNode(transmission);
                        this.UpdateLastEventMics();
                        if (transmission.ProcessReceive_AckBurst() && maxReceivePosition != AckFrame.RepeatedBurst)
                        {
                            this.resentTransmissionId = transmissionId;
                        }
                    }
                    else if (transmissionId != 0 && maxReceivePosition != AckFrame.RepeatedBurst)
                    {// SendTransmission has already been disposed due to reasons such as having already received response data. No transmission has the id 0, which stands for none in the two fields.
                        // A repeated acknowledgement does not tell that the peer has received another datagram.
                        if (transmissionId == this.resentTransmissionId)
                        {// The second acknowledgement of a single gene: the peer received it twice and both acknowledgements arrived, so it was sent again before the first one could arrive.
                            this.resentTransmissionId = 0;
                            this.ProcessSpuriousRetransmission();
                        }
                        else if (transmissionId == this.respondedTransmissionId)
                        {// The acknowledgement that every request gets; here it comes after the response has released the request. Another one shows that the peer received the gene twice.
                            this.respondedTransmissionId = 0;
                            this.resentTransmissionId = transmissionId;
                        }
                    }
                }
                else
                {// Block/Stream
                    if (span.Length < 6)
                    {
                        break;
                    }

                    var successiveReceivedPosition = BitConverter.ToInt32(span);
                    span = span.Slice(sizeof(int));
                    var numberOfPairs = BitConverter.ToUInt16(span);
                    span = span.Slice(sizeof(ushort));

                    var length = numberOfPairs * 8;
                    if (span.Length < length)
                    {
                        break;
                    }

                    if (this.sendTransmissions.TransmissionIdChain.TryGetValue(transmissionId, out var transmission))
                    {
                        this.UpdateAckedNode(transmission);
                        this.UpdateLastEventMics();
                        transmission.ProcessReceive_AckBlock(maxReceivePosition, successiveReceivedPosition, span, numberOfPairs);
                    }
                    else
                    {// SendTransmission has already been disposed due to reasons such as having already received response data.
                    }

                    span = span.Slice(length);
                }
            }

            this.AssignSendTransmissions(); // Acknowledged transmissions have been removed.
        }
    }

    internal void ProcessReceive_FirstGene(BytePool.RentedMemory toBeShared)
    {// First gene
        var span = toBeShared.Span;
        if (span.Length < FirstGeneFrame.LengthExcludingFrameType)
        {
            return;
        }

        // FirstGeneFrameCode
        var transmissionMode = BitConverter.ToUInt16(span);
        span = span.Slice(sizeof(ushort)); // 2
        var transmissionId = BitConverter.ToUInt32(span);
        span = span.Slice(sizeof(uint)); // 4
        var dataControl = (DataControl)BitConverter.ToUInt16(span);
        span = span.Slice(sizeof(ushort)); // 2
        var rttHint = BitConverter.ToInt32(span);
        span = span.Slice(sizeof(int)); // 4
        var totalGenes = BitConverter.ToInt32(span);

        if (dataControl < DataControl.Valid || dataControl > DataControl.Cancel ||
            (transmissionMode == 0 && (totalGenes <= 0 || totalGenes > this.Agreement.MaxBlockGenes || dataControl != DataControl.Valid)))
        {
            return;
        }

        if (transmissionMode == 0)
        {
            var payloadLength = toBeShared.Length - FirstGeneFrame.LengthExcludingFrameType;
            if (payloadLength > FirstGeneFrame.MaxGeneLength ||
                (totalGenes > 1 && payloadLength != FirstGeneFrame.MaxGeneLength) ||
                (totalGenes == 1 && payloadLength > this.Agreement.MaxBlockSize))
            {
                return;
            }
        }

        if (rttHint > 0)
        {
            this.AddRtt(rttHint);
        }

        ReceiveTransmission? transmission;
        long maxStreamLength = 0;
        ulong dataId = 0;
        var startStream = false;
        var responseStarted = false;
        var requestRepeated = false;
        using (this.receiveTransmissions.LockObject.EnterScope())
        {
            if (this.IsClosedOrDisposed)
            {// A close may have completed after authenticating this packet.
                return;
            }

            if (this.IsClient)
            {// Client side
                if (!this.receiveTransmissions.TransmissionIdChain.TryGetValue(transmissionId, out transmission) &&
                    !this.TryCreateEndedReceiver(transmissionId, out transmission))
                {// On the client side, it's necessary to create ReceiveTransmission in advance.
                    return;
                }
                else if (transmission.Mode != NetTransmissionMode.Initial)
                {// Processing the first packet is limited to the initial state, as the state gets cleared.
                    // An incomplete burst must not acknowledge the entire transmission.
                    this.RefreshReceiveTransmission(transmission); // The server resends the response: keep answering it.
                    goto ProcessGene;
                }

                if (transmissionMode == 0 && totalGenes <= this.Agreement.MaxBlockGenes)
                {// Block mode
                    transmission.SetState_Receiving(totalGenes);
                }
                else if (transmissionMode == 1)
                {// Stream mode
                    maxStreamLength = BitConverter.ToInt64(span);
                    span = span.Slice(sizeof(int) + sizeof(uint)); // 8
                    dataId = BitConverter.ToUInt64(span);

                    if (!this.Agreement.CheckStreamLength(maxStreamLength))
                    {
                        return;
                    }

                    transmission.SetState_ReceivingStream(maxStreamLength);
                    startStream = true;
                }
                else
                {
                    return;
                }

                this.RefreshReceiveTransmission(transmission);
                responseStarted = true;
            }
            else
            {// Server side
                if (this.receiveTransmissions.TransmissionIdChain.TryGetValue(transmissionId, out transmission))
                {// The same TransmissionId already exists.
                    this.RefreshReceiveTransmission(transmission); // The client resends the request. It would be handled again without the record.
                    requestRepeated = transmission.Mode == NetTransmissionMode.Disposed;
                    goto ProcessGene;
                }

                if (this.IsEndedRequest(transmissionId))
                {// A copy of a request that has ended. The client had stopped resending it when its record was released, so it is neither handled again nor acknowledged.
                    return;
                }

                this.CleanReceiveTransmission();

                // New transmission
                var count = this.receiveReceivedList.Count;
                if (count - this.Agreement.MaxTransmissions >= this.Agreement.MaxTransmissions)
                {// Maximum number reached: twice the limit. It is not written as a sum, because the limit may be the largest value.
                    // The client also limits its transmissions. The others are streams that it has sent completely, but that their readers have not consumed yet, and requests that it has abandoned.
                    // They must not keep new requests out: the genes of a request that is not accepted fill the send window of the client, and then its other requests stop, too.
                    if (count - this.CountReceiversHeldByReader() < this.Agreement.MaxTransmissions ||
                        !this.ReleaseAbandonedRequest())
                    {
                        return;
                    }
                }

                if (transmissionMode == 0 && totalGenes <= this.Agreement.MaxBlockGenes)
                {// Block mode
                    transmission = new(this, transmissionId, default, default);
                    transmission.SetState_Receiving(totalGenes);
                }
                else if (transmissionMode == 1)
                {// Stream mode
                    maxStreamLength = BitConverter.ToInt64(span);
                    span = span.Slice(sizeof(int) + sizeof(uint)); // 8
                    dataId = BitConverter.ToUInt64(span);

                    if (!this.Agreement.CheckStreamLength(maxStreamLength))
                    {
                        return;
                    }

                    transmission = new(this, transmissionId, default, default);
                    transmission.SetState_ReceivingStream(maxStreamLength);
                    startStream = true;
                }
                else
                {
                    return;
                }

                transmission.Goshujin = this.receiveTransmissions;
                transmission.ReceivedOrDisposedMics = Mics.FastSystem; // Received mics
                transmission.ReceivedOrDisposedNode = this.receiveReceivedList.AddLast(transmission);
                this.UpdateNewestRequest(transmissionId);
            }
        }

ProcessGene:
        this.UpdateLastEventMics();

        if (responseStarted)
        {// The request has arrived. Tell it before the response is processed, because a complete response lets the caller release the request.
            using (this.sendTransmissions.LockObject.EnterScope())
            {
                if (this.sendTransmissions.TransmissionIdChain.TryGetValue(transmissionId - this.ConnectionTerminal.ReceiveTransmissionGap, out var request) &&
                    request.ProcessReceive_Response())
                {
                    this.respondedTransmissionId = request.TransmissionId;
                }
            }
        }
        else if (requestRepeated)
        {// The client sent a request again that has been received: neither the acknowledgement nor the response had arrived then. The acknowledgement is sent again below.
            using (this.sendTransmissions.LockObject.EnterScope())
            {
                if (this.sendTransmissions.TransmissionIdChain.TryGetValue(transmissionId, out var response))
                {
                    response.ProcessReceive_RepeatedRequest();
                }
            }
        }

        // FirstGeneFrameCode (DataKind + DataId + Data...)
        transmission.ProcessReceive_Gene(dataControl, 0, toBeShared.Slice(16));

        if (startStream && transmission.Mode == NetTransmissionMode.Stream)
        {// Invoke stream
            if (this is ServerConnection serverConnection)
            {
                serverConnection.GetContext().InvokeStream(transmission, dataId, maxStreamLength);
            }
            else if (this is ClientConnection)
            {
                transmission.StartStream(dataId, maxStreamLength);
            }
        }

        if (Volatile.Read(ref this.earlyGeneCount) > 0)
        {// The network delivered following genes before this one.
            this.ProcessEarlyGenes(transmission);
        }
    }

    internal void ProcessReceive_FollowingGene(BytePool.RentedMemory toBeShared)
    {// Following gene
        var span = toBeShared.Span;
        if (span.Length < FollowingGeneFrame.LengthExcludingFrameType)
        {
            return;
        }

        // FollowingGeneFrameCode
        var transmissionId = BitConverter.ToUInt32(span);
        span = span.Slice(sizeof(uint));
        var dataControl = (DataControl)BitConverter.ToUInt16(span);
        span = span.Slice(sizeof(ushort)); // 2

        var dataPosition = BitConverter.ToInt32(span);
        if (dataPosition <= 0 || dataControl < DataControl.Valid || dataControl > DataControl.Cancel)
        {
            return;
        }

        ReceiveTransmission? transmission;
        using (this.receiveTransmissions.LockObject.EnterScope())
        {
            if (!this.receiveTransmissions.TransmissionIdChain.TryGetValue(transmissionId, out transmission) &&
                !this.TryCreateEndedReceiver(transmissionId, out transmission))
            {// No transmission
                if (this.IsServer && !this.IsClosedOrDisposed && !this.IsEndedRequest(transmissionId))
                {// The first gene, which creates the transmission, may have been overtaken by this one. A gene of a request that has ended is a copy, and its first gene would be ignored as well.
                    this.UpdateNewestRequest(transmissionId);
                    this.StoreEarlyGene(transmissionId, dataControl, dataPosition, toBeShared.Slice(FollowingGeneFrame.LengthExcludingFrameType));
                }

                return;
            }

            this.RefreshReceiveTransmission(transmission);
            if (transmission.Mode == NetTransmissionMode.Initial)
            {// The first gene of the response has not arrived, and the mode and the size are unknown without it.
                if (!this.IsClosedOrDisposed)
                {
                    this.StoreEarlyGene(transmissionId, dataControl, dataPosition, toBeShared.Slice(FollowingGeneFrame.LengthExcludingFrameType));
                }

                return;
            }
        }

        this.UpdateLastEventMics();
        transmission.ProcessReceive_Gene(dataControl, dataPosition, toBeShared.Slice(FollowingGeneFrame.LengthExcludingFrameType));
    }

    private bool TryCreateEndedReceiver(uint transmissionId, [NotNullWhen(true)] out ReceiveTransmission? transmission)
    {// using (this.receiveTransmissions.LockObject.EnterScope())
        // Client side: a response to a request that has ended, for example with a timeout. The server has needed so long for it that the record of the request has been released.
        // The genes of a response that nobody answers fill the send window of the server until it gives up, and its other responses wait meanwhile. So the record is created again, and tells the server to stop.
        if (!this.IsClient || this.IsClosedOrDisposed ||
            !TransmissionSequence.IsUpTo(transmissionId - this.ConnectionTerminal.ReceiveTransmissionGap, Volatile.Read(ref this.lastTransmissionId)))
        {
            transmission = default;
            return false;
        }

        transmission = new(this, transmissionId, default, default);
        transmission.DisposeTransmission();
        transmission.ReceivedOrDisposedMics = Mics.FastSystem;
        transmission.ReceivedOrDisposedNode = this.receiveDisposedList.AddLast(transmission);
        transmission.Goshujin = this.receiveTransmissions;
        return true;
    }

    private void StoreEarlyGene(uint transmissionId, DataControl dataControl, int dataPosition, BytePool.RentedMemory toBeShared)
    {// using (this.receiveTransmissions.LockObject.EnterScope())
        // Without the gene, a first gene that is delivered late costs a retransmission of every gene that arrived before it, although nothing was lost.
        var genes = this.earlyGenes ??= new EarlyGene[MaxEarlyGenes];
        ref var gene = ref genes[this.earlyGeneIndex];
        this.earlyGeneIndex = (this.earlyGeneIndex + 1) & (MaxEarlyGenes - 1);
        if (gene.Memory.IsRented)
        {// The oldest gene is replaced: its first gene is the least likely to arrive.
            gene.Memory.Return();
        }
        else
        {
            this.earlyGeneCount++;
        }

        gene.TransmissionId = transmissionId;
        gene.DataControl = dataControl;
        gene.DataPosition = dataPosition;
        gene.ReceivedMics = Mics.FastSystem;
        gene.Memory = toBeShared.IncrementAndShare();
    }

    private void ProcessEarlyGenes(ReceiveTransmission transmission)
    {
        while (true)
        {
            DataControl dataControl = default;
            var dataPosition = 0;
            BytePool.RentedMemory memory = default;
            using (this.receiveTransmissions.LockObject.EnterScope())
            {
                if (this.earlyGeneCount > 0 && this.earlyGenes is { } genes)
                {
                    for (var i = 0; i < genes.Length; i++)
                    {
                        ref var gene = ref genes[i];
                        if (gene.Memory.IsRented && gene.TransmissionId == transmission.TransmissionId)
                        {
                            dataControl = gene.DataControl;
                            dataPosition = gene.DataPosition;
                            memory = gene.Memory;
                            gene.Memory = default;
                            this.earlyGeneCount--;
                            break;
                        }
                    }
                }
            }

            if (!memory.IsRented)
            {
                return;
            }

            // The transmission checks the gene like one that arrives now.
            try
            {
                transmission.ProcessReceive_Gene(dataControl, dataPosition, memory);
            }
            finally
            {// The gene may complete the transmission, which runs the handler or the callback of the application, and that may throw. The place was emptied under the lock, so this is the only reference.
                memory.Return();
            }
        }
    }

    private void ReleaseEarlyGenes(long limitMics)
    {// using (this.receiveTransmissions.LockObject.EnterScope())
        if (this.earlyGeneCount > 0 && this.earlyGenes is { } genes)
        {
            for (var i = 0; i < genes.Length; i++)
            {
                ref var gene = ref genes[i];
                if (gene.Memory.IsRented && gene.ReceivedMics < limitMics)
                {
                    gene.Memory.Return();
                    gene.Memory = default;
                    this.earlyGeneCount--;
                }
            }
        }
    }

    private void RememberEndedRequest(uint transmissionId)
    {// using (this.receiveTransmissions.LockObject.EnterScope())
        // The packets are authenticated, but nothing in a packet tells a copy from the original. The memory is bounded, so it is not a protection against replay.
        var ids = this.endedRequestIds ??= new uint[MinEndedRequestIds];
        if (this.endedRequestCount == ids.Length && ids.Length < MaxEndedRequestIds)
        {// Full for the first time at this size: the oldest id is at the start, so the ring continues behind the copied ids.
            this.endedRequestIndex = ids.Length;
            Array.Resize(ref ids, ids.Length << 1);
            this.endedRequestIds = ids;
        }

        ids[this.endedRequestIndex] = transmissionId;
        this.endedRequestIndex = (this.endedRequestIndex + 1) & (ids.Length - 1);
        if (this.endedRequestCount < ids.Length)
        {
            this.endedRequestCount++;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsEndedRequest(uint transmissionId)
    {// using (this.receiveTransmissions.LockObject.EnterScope())
        // Called for the first gene of every new request of a server connection, and for a following gene without a transmission: a vectorized search of up to 16 KB, and nothing as long as no record has been released.
        return this.endedRequestCount > 0 && this.endedRequestIds.AsSpan(0, this.endedRequestCount).Contains(transmissionId);
    }

    private int CountReceiversHeldByReader()
    {// using (this.receiveTransmissions.LockObject.EnterScope())
        // Only called when the number of transmissions has reached the limit.
        var held = 0;
        for (var node = this.receiveReceivedList.First; node is not null; node = node.Next)
        {
            if (node.Value.IsHeldByReader)
            {
                held++;
            }
        }

        return held;
    }

    internal void ProcessReceive_Knock(BytePool.RentedMemory toBeShared)
    {// KnockResponseFrameCode
        if (toBeShared.Memory.Length < (KnockFrame.Length - 2))
        {
            return;
        }

        ReceiveTransmission? transmission;
        var transmissionId = BitConverter.ToUInt32(toBeShared.Span);
        var refresh = false;
        using (this.receiveTransmissions.LockObject.EnterScope())
        {
            if (!this.receiveTransmissions.TransmissionIdChain.TryGetValue(transmissionId, out transmission))
            {
                if (this.IsServer && !TransmissionSequence.IsUpTo(transmissionId, this.newestRequestId))
                {// The client has opened the connection again, and has not sent a request yet (ClientConnection.SendOpeningKnock).
                    this.UpdateLastEventMics();
                }

                return;
            }

            if (transmission.Mode == NetTransmissionMode.Initial)
            {
                return;
            }

            // The sender knocks while the receive window is full, so the local reader may simply be slow. Keep the transmission and
            // the connection alive while the reader still consumes data, but not indefinitely: a reader that stopped must not hold them.
            if (transmission.Mode == NetTransmissionMode.Stream &&
                Mics.FastSystem - transmission.LastReadMics < NetConstants.MaxStreamReadStallMics)
            {
                refresh = this.RefreshReceiveTransmission(transmission);
            }
        }

        if (refresh)
        {
            this.UpdateLastEventMics();
        }

        this.SendReceivePosition(transmission.TransmissionId, transmission.AdvertiseReceivePosition());
    }

    internal void SendReceivePosition(uint transmissionId, int maxReceivePosition)
    {// KnockResponseFrameCode: sent in response to a knock, or when the stream reader has freed space.
        Span<byte> frame = stackalloc byte[KnockResponseFrame.Length];
        var span = frame;
        BitConverter.TryWriteBytes(span, (ushort)FrameType.KnockResponse);
        span = span.Slice(sizeof(ushort));
        BitConverter.TryWriteBytes(span, transmissionId);
        span = span.Slice(sizeof(uint));
        BitConverter.TryWriteBytes(span, maxReceivePosition);

        this.SendPriorityFrame(frame);
    }

    internal void ProcessReceive_KnockResponse(BytePool.RentedMemory toBeShared)
    {// KnockResponseFrameCode
        var span = toBeShared.Span;
        if (span.Length < (KnockResponseFrame.Length - 2))
        {
            return;
        }

        var transmissionId = BitConverter.ToUInt32(span);
        span = span.Slice(sizeof(uint));
        using (this.sendTransmissions.LockObject.EnterScope())
        {
            if (this.sendTransmissions.TransmissionIdChain.TryGetValue(transmissionId, out var transmission))
            {
                var maxReceivePosition = BitConverter.ToInt32(span);
                if (transmission.ProcessReceive_KnockResponse(maxReceivePosition))
                {// The receiver is alive but its reader has not freed the window yet; this is not an idle or lost transmission.
                    this.UpdateAckedNode(transmission);
                    this.UpdateLastEventMics();
                }

                if (NetConstants.LogLowLevelNet)
                {
                    this.Logger.GetWriter(LogLevel.Debug)?.Write($"KnockResponse: {maxReceivePosition}");
                }
            }
        }
    }

    internal bool CreatePacket(scoped ReadOnlySpan<byte> frame, out BytePool.RentedMemory rentArray)
    {// ProtectedPacketCode
        Debug.Assert(frame.Length > 0);
        if (frame.Length > PacketHeader.MaxFrameLength)
        {
            rentArray = default;
            return false;
        }

        var packetType = this is ClientConnection ? PacketType.Protected : PacketType.ProtectedResponse;
        var arrayOwner = PacketPool.Rent();
        var span = arrayOwner.AsSpan();
        var salt4 = RandomVault.Default.NextUInt32();

        // PacketHeaderCode, CreatePacketCode
        BitConverter.TryWriteBytes(span, (RelayId)0); // SourceRelayId
        span = span.Slice(sizeof(RelayId));
        BitConverter.TryWriteBytes(span, this.DestinationEndpoint.RelayId); // DestinationRelayId
        span = span.Slice(sizeof(RelayId));

        BitConverter.TryWriteBytes(span, salt4); // Salt
        span = span.Slice(sizeof(uint));

        BitConverter.TryWriteBytes(span, (ushort)packetType); // PacketType
        span = span.Slice(sizeof(ushort));

        BitConverter.TryWriteBytes(span, this.ConnectionId); // Id
        span = span.Slice(sizeof(ulong));

        var nonce8 = RandomVault.Default.NextUInt64();
        BitConverter.TryWriteBytes(span, nonce8); // Nonce8

        this.Encrypt(salt4, nonce8, frame, arrayOwner.AsSpan(PacketHeader.Length + ProtectedPacket.Length), out var written);
        rentArray = arrayOwner.AsMemory(0, PacketHeader.Length + ProtectedPacket.Length + written);
        return true;
    }

    internal void CreatePacket(scoped Span<byte> frameHeader, scoped ReadOnlySpan<byte> frameContent, out BytePool.RentedMemory rentMemory)
    {// ProtectedPacketCode
        Debug.Assert((frameHeader.Length + frameContent.Length) <= PacketHeader.MaxFrameLength);

        var packetType = this is ClientConnection ? PacketType.Protected : PacketType.ProtectedResponse;
        var arrayOwner = PacketPool.Rent();
        var span = arrayOwner.AsSpan();
        var salt4 = RandomVault.Default.NextUInt32();

        // PacketHeaderCode, CreatePacketCode
        BitConverter.TryWriteBytes(span, (RelayId)0); // SourceRelayId
        span = span.Slice(sizeof(RelayId));
        BitConverter.TryWriteBytes(span, this.DestinationEndpoint.RelayId); // DestinationRelayId
        span = span.Slice(sizeof(RelayId));

        BitConverter.TryWriteBytes(span, salt4); // Salt
        span = span.Slice(sizeof(uint));

        BitConverter.TryWriteBytes(span, (ushort)packetType); // PacketType
        span = span.Slice(sizeof(ushort));

        BitConverter.TryWriteBytes(span, this.ConnectionId); // Id
        span = span.Slice(sizeof(ulong));

        var nonce8 = RandomVault.Default.NextUInt64();
        BitConverter.TryWriteBytes(span, nonce8); // Nonce8
        span = span.Slice(sizeof(ulong));

        frameHeader.CopyTo(span);
        span = span.Slice(frameHeader.Length);
        frameContent.CopyTo(span);

        span = arrayOwner.Array.AsSpan(PacketHeader.Length + ProtectedPacket.Length);
        this.Encrypt(salt4, nonce8, span.Slice(0, frameHeader.Length + frameContent.Length), span, out var written);

        rentMemory = arrayOwner.AsMemory(0, PacketHeader.Length + ProtectedPacket.Length + written);
    }

    internal void CreateAckPacket(BytePool.RentedArray rentArray, int length, out int packetLength)
    {// ProtectedPacketCode
        var packetType = this is ClientConnection ? PacketType.Protected : PacketType.ProtectedResponse;
        var span = rentArray.AsSpan();
        var salt4 = RandomVault.Default.NextUInt32();

        // PacketHeaderCode, CreatePacketCode
        BitConverter.TryWriteBytes(span, (RelayId)0); // SourceRelayId
        span = span.Slice(sizeof(RelayId));
        BitConverter.TryWriteBytes(span, this.DestinationEndpoint.RelayId); // RelayId
        span = span.Slice(sizeof(RelayId));

        BitConverter.TryWriteBytes(span, salt4); // Salt
        span = span.Slice(sizeof(uint));

        BitConverter.TryWriteBytes(span, (ushort)packetType); // PacketType
        span = span.Slice(sizeof(ushort));

        BitConverter.TryWriteBytes(span, this.ConnectionId); // Id
        span = span.Slice(sizeof(ulong));

        var nonce8 = RandomVault.Default.NextUInt64();
        BitConverter.TryWriteBytes(span, nonce8); // Nonce8
        span = span.Slice(sizeof(ulong));

        BitConverter.TryWriteBytes(span, (ushort)FrameType.Ack); // Frame type

        this.Encrypt(salt4, nonce8, span.Slice(0, sizeof(ushort) + length), span, out var written);
        packetLength = PacketHeader.Length + ProtectedPacket.Length + written;
    }

    /// <inheritdoc/>
    public virtual void Dispose()
    {// Close the connection, but defer actual disposal for reuse.
        this.ConnectionTerminal.CloseInternal(this, true);
    }

    /// <inheritdoc/>
    public override string ToString()
    {
        var connectionString = "Connection";
        if (this is ServerConnection)
        {
            connectionString = "Server";
        }
        else if (this is ClientConnection)
        {
            connectionString = "Client";
        }

        return $"{connectionString} Id:{(ushort)this.ConnectionId:x4}, EndPoint:{this.DestinationEndpoint.ToString()}, Delivery:{this.DeliveryRatio.ToString("F2")} ({this.SendCount}/{this.SendCount + this.ResendCount})";
    }

    internal void Encrypt(uint salt4, ulong nonce8, ReadOnlySpan<byte> source, Span<byte> destination, out int written)
    {
        Debug.Assert(destination.Length >= (source.Length + ProtectedPacket.TagSize));

        Span<byte> nonce = stackalloc byte[32];
        this.CreateNonce(salt4, nonce8, nonce);

        written = source.Length + ProtectedPacket.TagSize;
        Aegis256.Encrypt(destination.Slice(0, written), source, nonce, this.EmbryoKey);
    }

    internal bool TryDecrypt(uint salt4, ulong nonce8, Span<byte> span, int spanMax, out int written)
    {
        written = 0;
        if (span.Length < ProtectedPacket.TagSize || span.Length > spanMax)
        {
            return false;
        }

        Span<byte> nonce = stackalloc byte[32];
        this.CreateNonce(salt4, nonce8, nonce);

        if (!Aegis256.TryDecrypt(span[..^ProtectedPacket.TagSize], span, nonce, this.EmbryoKey))
        {
            return false;
        }

        written = span.Length - ProtectedPacket.TagSize;
        return true;
    }

    internal void CloseAllTransmission()
    {
        using (this.sendTransmissions.LockObject.EnterScope())
        {
            foreach (var x in this.sendTransmissions)
            {
                if (x.IsDisposed)
                {
                    continue;
                }

                x.DisposeTransmission();
                // x.Goshujin = null;
            }

            // Since it's within a lock statement, manually clear it.
            // Every chain must be cleared; otherwise the transmissions stay linked in AckedListChain.
            this.sendTransmissions.ClearChains();
            this.AssignSendTransmissions(); // Also releases the requests waiting for a transmission.
        }

        using (this.receiveTransmissions.LockObject.EnterScope())
        {
            foreach (var x in this.receiveTransmissions)
            {
                x.DisposeTransmission();

                if (x.ReceivedOrDisposedNode is { } node)
                {
                    node.List?.Remove(node);
                    x.ReceivedOrDisposedNode = null;
                }

                // x.Goshujin = null;
            }

            // Since it's within a lock statement, manually clear it.
            // ReceiveTransmissionsCode
            this.receiveTransmissions.ClearChains();
            this.receiveReceivedList.Clear();
            this.receiveDisposedList.Clear();
            this.ReleaseEarlyGenes(long.MaxValue);
        }
    }

    internal void CloseSendTransmission(uint lastRequestId = 0)
    {// lastRequestId: only the requests up to this one, or the responses to them, end. 0: all.
        using (this.sendTransmissions.LockObject.EnterScope())
        {
            if (lastRequestId != 0)
            {
                foreach (var x in this.sendTransmissions.ToArray())
                {
                    if (TransmissionSequence.IsUpTo(x.TransmissionId, lastRequestId))
                    {
                        x.DisposeTransmission();
                        x.Goshujin = null; // Removes the transmission from every chain.
                    }
                }

                this.AssignSendTransmissions();
                return;
            }

            if (this.IsClient)
            {
                Volatile.Write(ref this.closedRequestId, this.lastTransmissionId);
            }

            foreach (var x in this.sendTransmissions)
            {
                if (x.IsDisposed)
                {
                    continue;
                }

                x.DisposeTransmission();
                // x.Goshujin = null;
            }

            // Since it's within a lock statement, manually clear it.
            // Every chain must be cleared; otherwise the transmissions stay linked in AckedListChain.
            this.sendTransmissions.ClearChains();
            this.AssignSendTransmissions(); // Also releases the requests waiting for a transmission.
        }
    }

    /// <summary>
    /// Completes every pending receive wait (responses, callbacks, and stream reads) with <see cref="NetResult.Closed"/>.
    /// The transmissions stay registered until they are cleaned so that resent genes are still acknowledged.<br/>
    /// A client keeps a stream whose received data has not been read yet: the reader gets that data first,
    /// and <see cref="NetResult.Closed"/> only if the stream is incomplete. The peer may have sent the whole response before the connection was closed.
    /// </summary>
    /// <param name="lastRequestId">Only the requests up to this one, or the responses to them, end. 0: all.</param>
    internal void CloseReceiveTransmission(uint lastRequestId = 0)
    {
        using (this.receiveTransmissions.LockObject.EnterScope())
        {
            var currentMics = Mics.FastSystem;
            var keepReadable = this.IsClient && (this.IsClosed || lastRequestId != 0); // A server cannot respond anymore. If all end although the connection is not closed here, it is not registered, so nothing would release the stream of a reader that has stopped.
            var node = this.receiveReceivedList.First;
            while (node is not null)
            {
                var nextNode = node.Next; // Remove() detaches the node, so read the successor first.
                var transmission = node.Value;
                if ((lastRequestId == 0 || TransmissionSequence.IsUpTo(transmission.TransmissionId, lastRequestId)) &&
                    (!keepReadable || !transmission.IsReadableAfterClose(currentMics, true)))
                {// ReceivedList -> DisposedList
                    this.receiveReceivedList.Remove(node);
                    this.receiveDisposedList.AddLast(node);
                    transmission.ReceivedOrDisposedMics = currentMics;
                    transmission.DisposeTransmission();
                }

                node = nextNode;
            }

            if (lastRequestId == 0)
            {
                this.ReleaseEarlyGenes(long.MaxValue);
            }
        }
    }

    /// <summary>
    /// Determines whether a closed connection still holds a stream whose received data is being read (see <see cref="CloseReceiveTransmission"/>).
    /// </summary>
    /// <param name="currentMics">The current time.</param>
    /// <returns><see langword="true"/> if disposing the connection would end such a stream.</returns>
    internal bool HasReadableStream(long currentMics)
    {
        if (this.ReceiveTransmissionsCount == 0)
        {// The usual case: nothing to lock.
            return false;
        }

        using (this.receiveTransmissions.LockObject.EnterScope())
        {
            for (var node = this.receiveReceivedList.First; node is not null; node = node.Next)
            {
                if (node.Value.IsReadableAfterClose(currentMics, false))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Releases the transmissions of a connection that is being closed: no further send completes, and no further response arrives.
    /// </summary>
    internal void CloseTransmissions()
    {
        this.CloseSendTransmission();
        this.CloseReceiveTransmission();
    }

    /// <summary>
    /// Releases the transmissions of the requests that have ended with a closing, while the connection is open for later ones.
    /// </summary>
    /// <param name="lastRequestId">The last request that has ended, or 0 if there is none.</param>
    internal void CloseEarlierTransmissions(uint lastRequestId)
    {
        if (lastRequestId != 0)
        {
            this.CloseSendTransmission(lastRequestId);
            this.CloseReceiveTransmission(lastRequestId);
        }
    }

    internal virtual void OnStateChanged()
    {
    }

    private SendTransmission? TryCreateSendTransmissionInternal()
    {// using (this.sendTransmissions.LockObject.EnterScope())
        if (this.IsClosedOrDisposed ||
            this.SendTransmissionsCount >= this.Agreement.MaxTransmissions)
        {
            return default;
        }

        uint transmissionId;
        do
        {// A sequence from a random start: a random id could be that of an ended receive transmission, which stays registered for a while.
            this.lastTransmissionId += TransmissionSequence.Step;
            transmissionId = this.lastTransmissionId;
        }
        while (transmissionId == 0 || this.sendTransmissions.TransmissionIdChain.ContainsKey(transmissionId));

        var sendTransmission = new SendTransmission(this, transmissionId);
        sendTransmission.Goshujin = this.sendTransmissions;
        return sendTransmission;
    }

    private void AssignSendTransmissions()
    {// using (this.sendTransmissions.LockObject.EnterScope())
        // Pass free transmissions to the waiting requests, or release the requests if the connection has been closed.
        while (this.sendTransmissionWaiters.TryPeek(out var waiter))
        {
            if (!waiter.Task.IsCompleted)
            {
                var sendTransmission = this.TryCreateSendTransmissionInternal();
                if (sendTransmission is null && !this.IsClosedOrDisposed)
                {// All transmissions are in use.
                    return;
                }

                waiter.SetResult(sendTransmission);
            }

            this.sendTransmissionWaiters.Dequeue();
        }
    }

    private bool RefreshReceiveTransmission(ReceiveTransmission transmission)
    {// using (this.receiveTransmissions.LockObject.EnterScope())
        // ReceiveTransmissionsCode
        if (transmission.ReceivedOrDisposedNode is { } node &&
            node.List == this.receiveReceivedList)
        {
            transmission.ReceivedOrDisposedMics = Mics.FastSystem; // Received mics
            this.receiveReceivedList.MoveToLast(node);
            return true;
        }
        else if (transmission.ReceivedOrDisposedNode is { } disposedNode &&
            disposedNode.List == this.receiveDisposedList)
        {// The peer still resends, so the acknowledgement was lost: keep the record that answers it, and keep the list ordered by time.
            // The result stays false, because an ended transmission does not show that the connection is in use.
            transmission.ReceivedOrDisposedMics = Mics.FastSystem; // Disposed mics
            this.receiveDisposedList.MoveToLast(disposedNode);
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CreateNonce(uint salt4, ulong nonce8, Span<byte> nonce)
    {
        Debug.Assert(nonce.Length == 32);

        var s = nonce;
        MemoryMarshal.Write(s, salt4);
        s = s.Slice(sizeof(uint));
        MemoryMarshal.Write(s, salt4);
        s = s.Slice(sizeof(uint));
        MemoryMarshal.Write(s, nonce8);
        s = s.Slice(sizeof(ulong));
        MemoryMarshal.Write(s, this.ConnectionId);
        s = s.Slice(sizeof(ulong));
        MemoryMarshal.Write(s, this.EmbryoSecret);
    }
}
