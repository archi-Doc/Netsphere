// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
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
public abstract class Connection : IDisposable
{
    private const int LowerRttLimit = 5_000; // 5ms
    private const int UpperRttLimit = 1_000_000; // 1000ms
    private const int MaxTaichi = 1 << 20;
    private const int DefaultRtt = 100_000; // 100ms
    private const int ResendMarginMics = 2_000_000; // 2s: a client resends a request until its next cleaning (1s interval), and the packet takes up to UpperRttLimit.
    private const int MaxLongDisposedRecords = 4_096; // Ended receive transmissions that a server keeps for the whole time in which the client may resend. It keeps more of them only for TransmissionDisposalMics.
    private const uint TransmissionIdStep = 0x9E3779B1; // Odd: every id is used before one repeats. Large: an id plus ConnectionTerminal.ReceiveTransmissionGap is not another id in use.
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
    /// Gets the most recent round-trip time in microseconds.
    /// </summary>
    public int LatestRtt
        => this.latestRtt;

    /// <summary>
    /// Gets the variation of the round-trip time in microseconds.
    /// </summary>
    public int RttVar
        => this.rttvar;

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

    internal bool Authenticated { get; private set; } // Whether an authenticated packet of the peer has been received.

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
    /// Gets a value shared only by both sides of this connection. <see cref="SignWithSalt{T}(T, SeedKey)"/> binds signatures to it.
    /// </summary>
    public ulong EmbryoSalt => BitConverter.ToUInt64(this.embryo.AsSpan(8));

    /// <summary>
    /// Gets a secret shared only by both sides of this connection. Do not disclose it.
    /// </summary>
    public ulong EmbryoSecret => BitConverter.ToUInt64(this.embryo.AsSpan(16));

    // public ulong EmbryoReserved => BitConverter.ToUInt64(this.embryo.AsSpan(24));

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

    // RTT
    private readonly Lock rttLock = new();
    private volatile int minimumRtt; // Minimum rtt (mics)
    private volatile int smoothedRtt; // Smoothed rtt (mics)
    private volatile int latestRtt; // Latest rtt (mics)
    private volatile int rttvar; // Rtt variation (mics)
    private int sendCount;
    private int resendCount;

    // Ack
    internal long AckMics; // using (AckBuffer.lockObject.EnterScope())
    internal Queue<AckBuffer.ReceiveTransmissionAndAckGene>? AckQueue; // using (AckBuffer.lockObject.EnterScope())

    // Connection lost
    internal int Taichi = 1;

    #endregion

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
        this.MinimumNumberOfRelays = connection.MinimumNumberOfRelays;
        this.UseIncomingRelay = connection.UseIncomingRelay;
        this.Authenticated = true;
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
        this.UpdateLastEventMics();
        if (state == State.Open && this is not ClientConnection { IsReverse: false })
        {// Reopened by a packet of the peer, or as the opposite side of its connection: the silence before does not count.
            // Connect() keeps the mark, because it does not know whether the peer is there. Otherwise a client that gives up early and connects again would never leave a lost connection.
            this.MarkAnswered();
        }

        this.OnStateChanged();
    }

    /// <summary>
    /// Signs a token so that it is valid on this connection only, which prevents another node from replaying it.
    /// </summary>
    /// <typeparam name="T">The type of the token, such as <see cref="AuthenticationToken"/> or <see cref="CertificateToken{T}"/>.</typeparam>
    /// <param name="value">The token to sign. Its salt and signature are set.</param>
    /// <param name="seedKey">The key that signs the token. It must be a signature key.</param>
    public void SignWithSalt<T>(T value, SeedKey seedKey)
        where T : ITinyhandSerializable<T>, ISignAndVerify
    {
        value.Salt = this.EmbryoSalt;
        seedKey.Sign(value);
    }

    /// <summary>
    /// Verifies the content and signature of a token, and that it was signed for this connection by <see cref="SignWithSalt{T}(T, SeedKey)"/>.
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

    // Call this only for a gene that was sent once. The acknowledgement of a resent gene may belong to the earlier datagram,
    // so it does not show that the retransmission timeout is long enough for the current round-trip time (Karn's algorithm).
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
    {// Waits in order of arrival while all transmissions are in use. The transmission is null on timeout, cancellation, or closure.
        if (!this.IsActive || timeout < TimeSpan.Zero || cancellationToken.IsCancellationRequested)
        {
            return default;
        }

        TaskCompletionSource<SendTransmission?> waiter;
        using (this.sendTransmissions.LockObject.EnterScope())
        {
            if (this.IsClosedOrDisposed)
            {
                return default;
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
                }
            }

            if (waiter.Task.Result is not { } assigned)
            {
                return default;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                assigned.Dispose();
                return default;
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
        }

        // Release receive transmissions that have elapsed a certain time since the last data reception.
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

            this.receiveReceivedList.Remove(node);
            transmission.DisposeTransmission(NetResult.Timeout);
            transmission.ReceivedOrDisposedNode = null;
            transmission.Goshujin = null;
        }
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

    internal void SendCloseFrame()
    {
        // this.SendPriorityFrame([]); // Close 1 (Obsolete)

        Span<byte> frame = stackalloc byte[2]; // Close 2
        var span = frame;
        BitConverter.TryWriteBytes(span, (ushort)FrameType.Close);
        span = span.Slice(sizeof(ushort));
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
            Connection? opposite = this is ClientConnection client ? client.BidirectionalConnection : (this as ServerConnection)?.BidirectionalConnection;
            opposite?.MarkAnswered(); // The peer keeps and releases both sides of a bidirectional connection together.
            if (!this.Authenticated)
            {
                this.Authenticated = true;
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
                this.ConnectionTerminal.ReopenServerConnection(serverConnection);
            }

            if (frameType == FrameType.Close)
            {// Close 2
                this.ConnectionTerminal.CloseInternal(this, false);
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
                        transmission.ProcessReceive_AckBurst();
                    }
                    else
                    {// SendTransmission has already been disposed due to reasons such as having already received response data.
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
        using (this.receiveTransmissions.LockObject.EnterScope())
        {
            if (this.IsClosedOrDisposed)
            {// A close may have completed after authenticating this packet.
                return;
            }

            if (this.IsClient)
            {// Client side
                if (!this.receiveTransmissions.TransmissionIdChain.TryGetValue(transmissionId, out transmission))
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
                    goto ProcessGene;
                }

                this.CleanReceiveTransmission();

                // New transmission
                if (this.receiveReceivedList.Count >= this.Agreement.MaxTransmissions)
                {// The client also limits its transmissions, so it has abandoned some of these. Release the ones that have been idle the longest.
                    this.CleanReceiveTransmission(NetConstants.TransmissionTimeoutMics, (int)this.Agreement.MaxTransmissions - 1);
                    if (this.receiveReceivedList.Count >= this.Agreement.MaxTransmissions)
                    {// Maximum number reached.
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
            }
        }

ProcessGene:
        this.UpdateLastEventMics();

        if (responseStarted)
        {// The request has arrived. Tell it before the response is processed, because a complete response lets the caller release the request.
            using (this.sendTransmissions.LockObject.EnterScope())
            {
                if (this.sendTransmissions.TransmissionIdChain.TryGetValue(transmissionId - this.ConnectionTerminal.ReceiveTransmissionGap, out var request))
                {
                    request.ProcessReceive_Response();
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
            else if (this is ClientConnection clientConnection)
            {
                transmission.StartStream(dataId, maxStreamLength);
            }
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
            if (!this.receiveTransmissions.TransmissionIdChain.TryGetValue(transmissionId, out transmission))
            {// No transmission
                return;
            }

            this.RefreshReceiveTransmission(transmission);
        }

        this.UpdateLastEventMics();
        transmission.ProcessReceive_Gene(dataControl, dataPosition, toBeShared.Slice(FollowingGeneFrame.LengthExcludingFrameType));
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
                span = span.Slice(sizeof(int));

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
        span = span.Slice(sizeof(ulong));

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
        }
    }

    internal void CloseSendTransmission()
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
    }

    /// <summary>
    /// Completes every pending receive wait (responses, callbacks, and stream reads) with <see cref="NetResult.Closed"/>.
    /// The transmissions stay registered until they are cleaned so that resent genes are still acknowledged.
    /// </summary>
    internal void CloseReceiveTransmission()
    {
        using (this.receiveTransmissions.LockObject.EnterScope())
        {
            var currentMics = Mics.FastSystem;
            while (this.receiveReceivedList.First is { } node)
            {// ReceivedList -> DisposedList
                var transmission = node.Value;
                this.receiveReceivedList.Remove(node);
                this.receiveDisposedList.AddLast(node);
                transmission.ReceivedOrDisposedMics = currentMics;
                transmission.DisposeTransmission();
            }
        }
    }

    /// <summary>
    /// Releases the transmissions of a connection that is being closed: no further send completes, and no further response arrives.
    /// </summary>
    internal void CloseTransmissions()
    {
        this.CloseSendTransmission();
        this.CloseReceiveTransmission();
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
            this.lastTransmissionId += TransmissionIdStep;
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
