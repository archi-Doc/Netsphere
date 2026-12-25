// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using Netsphere.Packet;

namespace Netsphere.Core;

[ValueLinkObject(Isolation = IsolationLevel.Serializable, Restricted = true)]
internal sealed partial class ReceiveTransmission : IDisposable
{
    // [Link(Name = "DisposedList", Type = ChainType.QueueList, AutoLink = false)]
    public ReceiveTransmission(Connection connection, uint transmissionId, TaskCompletionSource<NetResponse>? receivedTcs, IResponseChannelInternal? netUnion)
    {
        this.Connection = connection;
        this.TransmissionId = transmissionId;
        this.receivedTcs = receivedTcs;
        this.receivedNetUnion = netUnion;
    }

    #region FieldAndProperty

    public Connection Connection { get; }

    [Link(Primary = true, Type = ChainType.Unordered)]
    public uint TransmissionId { get; }

    public NetTransmissionMode Mode
    {
        get => this.mode;
        private set => this.mode = value;
    }

    public int MaxReceivePosition
    {
        get
        {
            using (this.lockObject.EnterScope())
            {
                if (this.genes is null)
                {// Disposed (Canceled)
                    return 0;
                }
                else
                {
                    return this.genes.DataPositionListChain.EndPosition;
                }
            }
        }
    }

    public int SuccessiveReceivedPosition
        => this.successiveReceivedPosition;

    internal bool IsDisposed
        => this.Mode == NetTransmissionMode.Disposed;

    /// <summary>
    /// Gets the request (a block or a stream) that must be sent before the peer can respond to this transmission.
    /// </summary>
    internal SendTransmission? RequestStream { get; init; }

    internal NetResult Result
    {
        get
        {
            using (this.lockObject.EnterScope())
            {
                return this.IsDisposed ? this.streamResult : NetResult.NotReceived;
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether this is a stream whose reader has not consumed the received data yet, and is not waiting for the peer.<br/>
    /// The peer may have sent everything and released its side, so it does not count such a stream as one of its transmissions anymore.
    /// </summary>
    internal bool IsHeldByReader
    {
        get
        {
            using (this.lockObject.EnterScope())
            {
                return this.HasUnreadData && this.readerPosition == int.MaxValue;
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether this is a stream with data that arrived in order and that the reader has not consumed yet.
    /// </summary>
    private bool HasUnreadData // using (this.lockObject.EnterScope())
        => this.Mode == NetTransmissionMode.Stream && this.genes is not null &&
        this.genes.DataPositionListChain.StartPosition < this.successiveReceivedPosition; // The window starts at the gene that the reader consumes next.

#pragma warning disable SA1401 // Fields should be private
    // Received/Disposed list, lock (Connection.receiveTransmissions.SyncObject)
    internal UnorderedLinkedList<ReceiveTransmission>.Node? ReceivedOrDisposedNode;
    internal long ReceivedOrDisposedMics;
    internal long LastReadMics; // When the stream reader last consumed data (or the stream started).
    internal Queue<int>? AckGene; // using (AckBuffer.lockObject.EnterScope())
#pragma warning restore SA1401 // Fields should be private

    private const int MaxDiscardNotices = 8; // A sender that does not understand the notice must not be kept busy by it.

    private readonly Lock lockObject = new();
    private volatile NetTransmissionMode mode;
    private int totalGene;
    private TaskCompletionSource<NetResponse>? receivedTcs;
    private IResponseChannelInternal? receivedNetUnion;
    private volatile int successiveReceivedPosition;
    private int receivedEndPosition; // The highest received position plus one (Block, Stream).
    private int discardNotices; // How often the sender has been told that this transmission was discarded.
    private int advertisedReceivePosition; // The last MaxReceivePosition reported to the sender of the stream.
    private int readerPosition = int.MaxValue; // SuccessiveReceivedPosition that the waiting stream reader needs in order to continue.
    private bool endsAfterReceivedData; // The connection was closed while the stream held unread data. The reader gets that data, and then the stream ends, also when the connection has been opened again.
    private StreamSignal? readerSignal;
    private NetResult streamResult = NetResult.Closed; // Successful block receipt or the stream reader's result; other disposal is reported as Closed.
    private ReceiveGene? gene0; // Gene 0
    private ReceiveGene? gene1; // Gene 1
    private ReceiveGene? gene2; // Gene 2
    private ReceiveGene.GoshujinClass? genes; // Multiple genes

    #endregion

    public void Dispose()
        => this.Dispose(NetResult.Closed);

    /// <summary>
    /// Gets how much longer a wait continues after its time limit, because the peer has made progress since the wait started.
    /// </summary>
    /// <param name="startedMics">When the wait started.</param>
    /// <param name="progressMics">When the peer last acknowledged or sent a packet of the awaited transmissions.</param>
    /// <param name="idleTimeout">How long the wait continues without further progress.</param>
    /// <returns>The time to wait again, or <see cref="TimeSpan.Zero"/> to end the wait.</returns>
    internal static TimeSpan GetIdleWait(long startedMics, long progressMics, TimeSpan idleTimeout)
    {
        if (progressMics <= startedMics)
        {// The peer has been silent: the time limit of the wait applies.
            return TimeSpan.Zero;
        }

        // Timers truncate to milliseconds. Round up, so that the last fraction does not turn into a busy loop.
        var remainingMics = progressMics + Mics.FromTimeSpan(idleTimeout) - Mics.FastSystem;
        return remainingMics <= 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(Math.Ceiling(remainingMics / 1_000d));
    }

    internal void Dispose(NetResult result)
    {
        this.Connection.RemoveTransmission(this);
        using (this.lockObject.EnterScope())
        {
            this.DisposeInternal(result);
        }
    }

    internal void DisposeTransmission(NetResult result = NetResult.Closed)
    {
        if (this.IsDisposed)
        {
            return;
        }

        using (this.lockObject.EnterScope())
        {
            this.DisposeInternal(this.endsAfterReceivedData ? NetResult.Closed : result); // The stream ended when its connection was closed, whatever releases it afterwards.
        }
    }

    internal void DisposeInternal(NetResult result = NetResult.Closed)
    {
        if (this.IsDisposed)
        {
            return;
        }

        this.streamResult = result;
        this.Mode = NetTransmissionMode.Disposed;
        this.readerSignal?.Close();
        this.gene0?.Dispose();
        this.gene1?.Dispose();
        this.gene2?.Dispose();
        if (this.genes is not null)
        {
            foreach (var x in this.genes)
            {
                x.Dispose();
            }

            this.genes = default; // this.genes.Clear();
        }

        if (this.receivedTcs is not null)
        {
            this.receivedTcs.TrySetResult(new(result));
            this.receivedTcs = null;
        }

        if (this.receivedNetUnion is { } channel)
        {
            this.receivedNetUnion = null;
            // Disposal may run while the connection's non-reentrant owner lock is held.
            // A callback is allowed to start another request on the same connection.
            QueueCallback(channel, result);
        }
    }

    internal bool HasExpired(long currentMics, long timeoutMics)
    {// using (Connection.receiveTransmissions.LockObject.EnterScope())
        // True if neither the peer nor the local reader has made progress within the timeout. The caller has checked ReceivedOrDisposedMics.
        Debug.Assert(currentMics >= this.ReceivedOrDisposedMics + timeoutMics);

        if (this.RequestStream is { } requestStream && this.Mode == NetTransmissionMode.Initial)
        {// The peer responds after it has received the whole request, so wait from the last acknowledgement of the request, as long as an idle connection is retained.
            // Once the response has started, the rules below apply to it.
            if (this.receivedNetUnion is not null)
            {// No Wait() limits a callback request, so apply its time limit here.
                return currentMics - requestStream.AckedMics >= timeoutMics;
            }

            return requestStream.IsDisposed &&
                currentMics - requestStream.AckedMics >= Math.Max(timeoutMics, this.Connection.Agreement.MinimumConnectionRetentionMics);
        }

        using (this.lockObject.EnterScope())
        {
            if (this.HasUnreadData && this.readerPosition == int.MaxValue)
            {// The peer may have sent everything, and the local reader is still consuming the received data (it is not waiting for the peer).
                return currentMics >= this.LastReadMics + NetConstants.MaxStreamReadStallMics;
            }
        }

        return true;
    }

    /// <summary>
    /// Determines whether the reader of a stream can still consume received data after the connection has been closed.
    /// </summary>
    /// <param name="currentMics">The current time.</param>
    /// <param name="closing"><see langword="true"/> when the connection is being closed and keeps the stream: the stream then ends after the received data, and a waiting reader is resumed to read it.</param>
    /// <returns><see langword="true"/> if received data is unread, and the reader has not stopped for <see cref="NetConstants.MaxStreamReadStallMics"/>.</returns>
    internal bool IsReadableAfterClose(long currentMics, bool closing)
    {// using (Connection.receiveTransmissions.LockObject.EnterScope())
        using (this.lockObject.EnterScope())
        {
            // A reader that waits for more genes than have arrived is included: it may just have been signaled, for example for the end of the stream.
            if (!this.HasUnreadData || currentMics >= this.LastReadMics + NetConstants.MaxStreamReadStallMics)
            {
                return false;
            }

            if (closing)
            {// The peer has released the stream, or releases it when it learns of the close. Opening the connection again does not bring the stream back.
                this.endsAfterReceivedData = true;
                this.readerSignal?.Set();
            }

            return true;
        }
    }

    internal int AdvertiseReceivePosition()
    {// Gets MaxReceivePosition in order to report it to the sender.
        using (this.lockObject.EnterScope())
        {
            return this.AdvertiseReceivePositionInternal();
        }
    }

    /// <summary>
    /// Writes the ranges of the genes that were received beyond <see cref="SuccessiveReceivedPosition"/>, in ascending order.<br/>
    /// A range is reported when its genes arrive, and that acknowledgement may be lost. The sender would take the genes for lost, so every acknowledgement repeats the ranges.
    /// </summary>
    /// <param name="span">The destination. Each range takes two integers (start, end).</param>
    /// <returns>The number of ranges written.</returns>
    internal int WriteReceivedRanges(Span<byte> span)
    {
        using (this.lockObject.EnterScope())
        {
            var end = this.receivedEndPosition;
            if (this.genes is null || end <= this.successiveReceivedPosition + 1)
            {// Disposed, or nothing was received out of order.
                return 0;
            }

            var chain = this.genes.DataPositionListChain;
            var numberOfPairs = 0;
            var start = -1;
            for (var i = this.successiveReceivedPosition + 1; i <= end; i++)
            {// The gene at the successive position is missing, and so is the gene at the end position.
                if (i < end && chain.GetOrDefault(i)?.IsReceived == true)
                {
                    if (start < 0)
                    {
                        start = i;
                    }
                }
                else if (start >= 0)
                {
                    if (span.Length < sizeof(int) * 2)
                    {
                        break;
                    }

                    BitConverter.TryWriteBytes(span, start);
                    span = span.Slice(sizeof(int));
                    BitConverter.TryWriteBytes(span, i);
                    span = span.Slice(sizeof(int));
                    numberOfPairs++;
                    start = -1;
                }
            }

            return numberOfPairs;
        }
    }

    internal async Task<NetResponse> Wait(Task<NetResponse> task, int timeoutInMilliseconds, CancellationToken cancellationToken)
    {
        var received = false;
        try
        {
            var outcome = await this.WaitCore(task, timeoutInMilliseconds, cancellationToken).ConfigureAwait(false);
            received = outcome.Received;
            return outcome.Response;
        }
        finally
        {
            if (!received)
            {
                _ = task.ContinueWith(static completed => completed.Result.Return(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
            }
        }
    }

    internal async Task<NetResponse> Wait(Task<NetResponse> task, TimeSpan timeout, CancellationToken cancellationToken, TimeSpan idleTimeout = default)
    {// The timeout limits the wait while the peer is silent. After the peer has acknowledged the request or sent a part of the response, the wait ends when nothing follows for idleTimeout.
        var received = false;
        try
        {
            var startedMics = Mics.FastSystem;
            while (true)
            {
                try
                {
                    var response = await task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
                    received = true;
                    return response;
                }
                catch (TimeoutException)
                {
                    // The cleanup also moves the time of a receiver that it keeps, so the time counts only after the response has started.
                    var progressMics = this.Mode == NetTransmissionMode.Initial ? 0 : Volatile.Read(ref this.ReceivedOrDisposedMics);
                    if (this.RequestStream is { } requestStream)
                    {
                        progressMics = Math.Max(progressMics, Volatile.Read(ref requestStream.AckedMics));
                    }

                    timeout = GetIdleWait(startedMics, progressMics, idleTimeout);
                    if (timeout == TimeSpan.Zero)
                    {
                        throw;
                    }
                }
            }
        }
        finally
        {
            if (!received)
            {
                _ = task.ContinueWith(static completed => completed.Result.Return(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
            }
        }
    }

    internal void SetState_Receiving(int totalGene)
    {
        using var scope = this.lockObject.EnterScope();
        if (this.Mode != NetTransmissionMode.Initial || totalGene <= 0 || totalGene > this.Connection.Agreement.MaxBlockGenes)
        {
            return;
        }

        if (totalGene <= NetHelper.BurstGenes)
        {
            this.Mode = NetTransmissionMode.Burst;
        }
        else
        {
            this.Mode = NetTransmissionMode.Block;

            this.genes = new();
            this.genes.DataPositionListChain.Resize(totalGene);
            for (var i = 0; i < totalGene; i++)
            {
                var gene = new ReceiveGene();
                gene.Goshujin = this.genes;
                this.genes.DataPositionListChain.Add(gene);
            }
        }

        this.totalGene = totalGene;
    }

    internal void SetState_ReceivingStream(long maxLength)
    {
        using var scope = this.lockObject.EnterScope();
        if (this.Mode != NetTransmissionMode.Initial || !this.Connection.Agreement.CheckStreamLength(maxLength))
        {
            return;
        }

        this.Mode = NetTransmissionMode.Stream;
        this.totalGene = -1;
        this.LastReadMics = Mics.FastSystem;

        var info = NetHelper.CalculateGene(Math.Min(maxLength, this.Connection.Agreement.StreamBufferSize));
        var numberOfGenes = Math.Min(this.Connection.Agreement.StreamBufferGenes, info.NumberOfGenes + 1); // +1 for last complete gene.

        this.genes = new();
        this.genes.DataPositionListChain.Resize(numberOfGenes);
        for (var i = 0; i < numberOfGenes; i++)
        {
            var gene = new ReceiveGene();
            gene.Goshujin = this.genes;
            this.genes.DataPositionListChain.Add(gene);
        }

        this.advertisedReceivePosition = numberOfGenes; // The sender starts with the same window.
        this.readerSignal = new();
    }

    internal void ProcessReceive_Gene(DataControl dataControl, int dataPosition, BytePool.RentedMemory toBeShared)
    {// this.Mode == NetTransmissionMode.Burst or NetTransmissionMode.Block or NetTransmissionMode.Stream
        var completeFlag = false;
        var burst = false;
        TaskCompletionSource<NetResponse>? receivedTcs = null;
        IResponseChannelInternal? receivedNetUnion = null;
        uint dataKind = 0;
        ulong dataId = 0;
        BytePool.RentedMemory rentMemory = default;
        using (this.lockObject.EnterScope())
        {
            if (dataPosition < 0 || dataControl < DataControl.Valid || dataControl > DataControl.Cancel)
            {
                return;
            }

            if (this.Mode == NetTransmissionMode.Burst || this.Mode == NetTransmissionMode.Block)
            {
                if (dataPosition >= this.totalGene || dataControl != DataControl.Valid)
                {
                    return;
                }

                var payloadLength = toBeShared.Length - (dataPosition == 0 ? 12 : 0);
                var maxLength = dataPosition == 0 ? FirstGeneFrame.MaxGeneLength : FollowingGeneFrame.MaxGeneLength;
                if (payloadLength < 0 || payloadLength > maxLength ||
                    (dataPosition < this.totalGene - 1 && payloadLength != maxLength))
                {
                    return;
                }

                if (dataPosition == this.totalGene - 1)
                {
                    var totalLength = this.totalGene == 1
                        ? payloadLength
                        : FirstGeneFrame.MaxGeneLength + ((long)(this.totalGene - 2) * FollowingGeneFrame.MaxGeneLength) + payloadLength;
                    if ((this.totalGene > 1 && payloadLength == 0) || totalLength > this.Connection.Agreement.MaxBlockSize)
                    {
                        return;
                    }
                }
            }
            else if (this.Mode == NetTransmissionMode.Stream && dataPosition == 0 && toBeShared.Length < 12)
            {
                return;
            }

            if (this.Mode == NetTransmissionMode.Disposed)
            {// The case that the ACK has not arrived after the receive transmission was disposed.
                if (this.totalGene >= 0)
                {
                    if (this.streamResult != NetResult.Success)
                    {// A discarded block cannot acknowledge genes it never received. Tell the sender instead: it would resend the genes until it gives up, and they fill its window meanwhile.
                        if (this.discardNotices < MaxDiscardNotices &&
                            this.Connection.ConnectionTerminal.AckQueue.AckDiscarded(this.Connection, this))
                        {// Genes that arrive together share a notice.
                            this.discardNotices++;
                        }

                        return;
                    }

                    if (dataPosition >= this.totalGene || dataControl != DataControl.Valid)
                    {
                        return;
                    }

                    if (this.totalGene <= NetHelper.BurstGenes)
                    {
                        this.Connection.ConnectionTerminal.AckQueue.AckBurst(this.Connection, this);
                        return;
                    }
                }

                this.Connection.ConnectionTerminal.AckQueue.AckBlock(this.Connection, this, dataPosition);
                return;
            }
            else if (this.Mode == NetTransmissionMode.Initial)
            {// The packet must be discarded since the first packet has not been received and the receiving mode is unknown.
                return;
            }

            if (this.Mode == NetTransmissionMode.Burst)
            {// Single send/recv
                if (dataPosition == 0)
                {
                    this.gene0 ??= new();
                    this.gene0.SetRecv(dataControl, toBeShared);
                }
                else if (dataPosition == 1)
                {
                    this.gene1 ??= new();
                    this.gene1.SetRecv(dataControl, toBeShared);
                }
                else if (dataPosition == 2)
                {
                    this.gene2 ??= new();
                    this.gene2.SetRecv(dataControl, toBeShared);
                }

                if (this.totalGene == 1)
                {
                    completeFlag =
                        this.gene0?.IsReceived == true;
                }
                else if (this.totalGene == 2)
                {
                    completeFlag =
                        this.gene0?.IsReceived == true &&
                        this.gene1?.IsReceived == true;
                }
                else if (this.totalGene == 3)
                {
                    completeFlag =
                        this.gene0?.IsReceived == true &&
                        this.gene1?.IsReceived == true &&
                        this.gene2?.IsReceived == true;
                }
            }
            else if (this.genes is not null)
            {// Block, Stream
                // Console.WriteLine(dataPosition);
                var chain = this.genes.DataPositionListChain;
                if (this.Mode == NetTransmissionMode.Stream)
                {// Stream
                    if (dataPosition >= chain.EndPosition)
                    {// Beyond the receive window (no ack)
                        return;
                    }

                    // A position below the window has already been consumed. GetOrDefault() returns null for it, and the ack below
                    // stops the sender from resending it when the original ack was lost.
                }

                /*else if (this.Mode == NetTransmissionMode.Block)
                { //  Check anyway in chain.GetOrDefault(dataPosition).
                    if (dataPosition < 0 ||
                    dataPosition >= this.totalGene)
                    {// Out of range
                        return;
                    }
                }*/

                if (chain.GetOrDefault(dataPosition) is { } gene)
                {
                    gene.SetRecv(dataControl, toBeShared);
                    if (this.receivedEndPosition <= dataPosition)
                    {
                        this.receivedEndPosition = dataPosition + 1;
                    }

                    if (this.successiveReceivedPosition == dataPosition)
                    {
                        var position = dataPosition;
                        var control = dataControl;
                        while (chain.GetOrDefault(++position) is { } g && g.IsReceived)
                        {
                            control = g.DataControl;
                        }

                        this.successiveReceivedPosition = position;
                        if (position >= this.readerPosition || control != DataControl.Valid)
                        {// The stream reader can continue. Complete and Cancel are the last genes of a stream.
                            this.readerSignal?.Set();
                        }
                    }

                    if (this.Mode == NetTransmissionMode.Block)
                    {
                        if (this.successiveReceivedPosition >= this.totalGene)
                        {
                            completeFlag = true;
                        }
                    }

                    /*else if (this.Mode == NetTransmissionMode.Stream)
                    {
                        if (dataControl == DataControl.Complete ||
                            dataControl == DataControl.Cancel)
                        {
                            this.totalGene = dataPosition;
                        }
                    }*/
                }
            }

            if (completeFlag)
            {// Complete (Burst, Block)
                this.ProcessReceive_GeneComplete(out dataKind, out dataId, out rentMemory);
                burst = this.Mode == NetTransmissionMode.Burst;
                receivedTcs = this.receivedTcs;
                receivedNetUnion = this.receivedNetUnion;
                this.receivedTcs = default;
                this.receivedNetUnion = default;
                // this.Goshujin = null; // -> this.Connection.RemoveTransmission(this);
                this.DisposeInternal(NetResult.Success);
            }
        }

        this.Connection.UpdateLastEventMics();

        // Send Ack
        if (burst || this.Mode == NetTransmissionMode.Burst)
        {// Fast Ack
            if (completeFlag)
            {
                if (this.Connection.Agreement.MaxTransmissions < 10)
                {// Instant
                    if (NetConstants.LogLowLevelNet)
                    {
                        this.Connection.Logger.GetWriter(LogLevel.Debug)?.Write($"{this.Connection.ConnectionIdText} Send Instant Ack {this.totalGene} to {this.Connection.DestinationEndpoint}");
                    }

                    Span<byte> ackFrame = stackalloc byte[2 + 4 + 4];
                    var span = ackFrame;
                    BitConverter.TryWriteBytes(span, (ushort)FrameType.Ack);
                    span = span.Slice(sizeof(ushort));
                    BitConverter.TryWriteBytes(span, (int)-1);
                    span = span.Slice(sizeof(int));
                    BitConverter.TryWriteBytes(span, this.TransmissionId);
                    span = span.Slice(sizeof(uint));

                    Debug.Assert(span.Length == 0);
                    this.Connection.SendPriorityFrame(ackFrame);
                }
                else
                {// Defer
                    // this.Connection.Logger.GetWriter(LogLevel.Debug)?.Write($"{this.Connection.ConnectionIdText} Send Ack 0 - {this.totalGene}");

                    this.Connection.ConnectionTerminal.AckQueue.AckBurst(this.Connection, this);
                }
            }
        }
        else
        {// Ack (TransmissionId, GenePosition)
            this.Connection.ConnectionTerminal.AckQueue.AckBlock(this.Connection, this, dataPosition);
        }

        if (completeFlag)
        {// Receive complete
            this.Connection.RemoveTransmission(this);

            if (rentMemory.IsRented)
            {
                try
                {
                    if (this.Connection is ServerConnection serverConnection)
                    {// InvokeServer: Connection, NetTransmission, Owner
                        var transmissionContext = new TransmissionContext(serverConnection, this.TransmissionId, dataKind, dataId, rentMemory.IncrementAndShare());
                        serverConnection.GetContext().InvokeSync(transmissionContext);
                    }

                    if (receivedTcs is not null)
                    {
                        var response = new NetResponse(NetResult.Success, dataId, 0, rentMemory.IncrementAndShare());
                        if (!receivedTcs.TrySetResult(response))
                        {
                            response.Return();
                        }
                    }

                    receivedNetUnion?.Invoke(new NetResponse(NetResult.Success, dataId, 0, rentMemory));
                }
                finally
                {
                    rentMemory.Return();
                }
            }
        }
    }

    internal void StartStream(ulong dataId, long maxStreamLength)
    {
        TaskCompletionSource<NetResponse>? receivedTcs;
        using (this.lockObject.EnterScope())
        {
            receivedTcs = this.receivedTcs;
            this.receivedTcs = default;
        }

        if (receivedTcs is not null)
        {
            receivedTcs.TrySetResult(new(NetResult.Success, dataId, maxStreamLength, default));
        }
    }

    internal void ProcessReceive_GeneComplete(out uint dataKind, out ulong dataId, out BytePool.RentedMemory toBeMoved)
    {// using (this.lockObject.EnterScope())
        if (this.genes is null)
        {// Single send/recv
            var span = this.gene0!.Packet.Span;
            dataKind = BitConverter.ToUInt32(span);
            span = span.Slice(sizeof(uint));
            dataId = BitConverter.ToUInt64(span);

            var firstPacket = this.gene0!.Packet.Slice(12);
            var length = firstPacket.Span.Length;
            if (this.totalGene == 1)
            {
                toBeMoved = firstPacket.IncrementAndShare();
            }
            else if (this.totalGene == 2)
            {
                length += this.gene1!.Packet.Span.Length;
                toBeMoved = BytePool.Default.Rent(length).AsMemory(0, length);

                span = toBeMoved.Span;
                firstPacket.Span.CopyTo(span);
                span = span.Slice(firstPacket.Span.Length);
                this.gene1!.Packet.Span.CopyTo(span);
            }
            else if (this.totalGene == 3)
            {
                length += this.gene1!.Packet.Span.Length;
                length += this.gene2!.Packet.Span.Length;
                toBeMoved = BytePool.Default.Rent(length).AsMemory(0, length);

                span = toBeMoved.Span;
                firstPacket.Span.CopyTo(span);
                span = span.Slice(firstPacket.Span.Length);
                this.gene1!.Packet.Span.CopyTo(span);
                span = span.Slice(this.gene1!.Packet.Span.Length);
                this.gene2!.Packet.Span.CopyTo(span);
            }
            else
            {
                toBeMoved = default;
            }

            return;
        }
        else
        {// Multiple send/recv
            // First
            var firstGene = this.genes.DataPositionListChain.GetOrDefault(0);
            if (firstGene is null)
            {
                goto Abort;
            }

            var span = firstGene.Packet.Span;
            dataKind = BitConverter.ToUInt32(span);
            span = span.Slice(sizeof(uint));
            dataId = BitConverter.ToUInt64(span);

            var firstSpan = firstGene.Packet.Slice(12).Span;
            var length = firstSpan.Length;

            // Last
            var lastGene = this.genes.DataPositionListChain.GetOrDefault(this.totalGene - 1);
            if (lastGene is null)
            {
                goto Abort;
            }

            length += (FollowingGeneFrame.MaxGeneLength * (this.totalGene - 2)) + lastGene.Packet.Span.Length;
            toBeMoved = BytePool.Default.Rent(length).AsMemory(0, length);
            span = toBeMoved.Span;

            firstSpan.CopyTo(span);
            span = span.Slice(firstSpan.Length);
            for (var i = 1; i < this.totalGene; i++)
            {
                var gene = this.genes.DataPositionListChain.GetOrDefault(i);
                if (gene is null)
                {
                    toBeMoved.Return();
                    goto Abort;
                }

                var src = gene.Packet.Span;
                src.CopyTo(span);
                span = span.Slice(src.Length);
            }

            Debug.Assert(span.Length == 0);
            return;
        }

Abort:
        dataKind = 0;
        dataId = 0;
        toBeMoved = default;
    }

    internal void ProcessDispose()
    {
        if (!this.IsDisposed)
        {
            this.Dispose();
        }
    }

    internal async ValueTask<(NetResult Result, int Written)> ProcessReceive(ReceiveStream stream, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        int written = 0;
        if (this.Mode != NetTransmissionMode.Stream || this.readerSignal is not { } signal)
        {// Reporting Completed here for an externally disposed stream would hide truncation.
            return (this.streamResult, written);
        }

        int remaining = buffer.Length;
        while (true)
        {
            int receivePosition;
            using (this.lockObject.EnterScope())
            {
                this.readerPosition = int.MaxValue;
                if (cancellationToken.IsCancellationRequested)
                {
                    this.DisposeInternal(NetResult.Canceled);
                    goto Cancel;
                }

                var active = !this.endsAfterReceivedData && this.Connection.IsActive; // A closed connection keeps a stream until the data that it has received is read (IsReadableAfterClose), so read it first.
                if (this.Mode != NetTransmissionMode.Stream)
                {
                    return (this.streamResult, written);
                }

                var chain = this.genes?.DataPositionListChain;
                if (chain is null)
                {
                    return (NetResult.Closed, written);
                }

                while (chain.GetOrDefault(stream.CurrentGene) is { } gene)
                {
                    if (gene.IsReceived && gene.DataControl == DataControl.Cancel)
                    {// A cancellation also cancels an empty stream; reaching its zero length is not successful completion.
                        this.DisposeInternal(NetResult.Canceled);
                        goto Cancel;
                    }
                    else if (stream.ReceivedLength >= stream.MaxStreamLength)
                    {// Complete
                        this.DisposeInternal(NetResult.Completed);
                        goto Complete;
                    }
                    else if (remaining == 0)
                    {
                        break;
                    }
                    else if (!gene.IsReceived)
                    {// Wait for data arrival.
                        break;
                    }

                    var originalLength = gene.Packet.Span.Length;
                    var length = originalLength;
                    if (gene.DataControl == DataControl.Complete)
                    {// Complete
                        this.DisposeInternal(NetResult.Completed);
                        goto Complete;
                    }

                    if (stream.CurrentGene == 0 &&
                        stream.CurrentPosition < 12)
                    {// First gene
                        stream.CurrentPosition = 12;
                    }

                    length -= stream.CurrentPosition;
                    if (length > remaining)
                    {
                        length = remaining;
                    }

                    length = (int)Math.Min(length, stream.MaxStreamLength - stream.ReceivedLength);
                    gene.Packet.Span.Slice(stream.CurrentPosition, length).CopyTo(buffer.Span);
                    buffer = buffer.Slice(length);
                    written += length;
                    remaining -= length;
                    stream.ReceivedLength += length;
                    stream.CurrentPosition += length;
                    this.LastReadMics = Mics.FastSystem;

                    if (stream.CurrentPosition >= originalLength)
                    {
                        Debug.Assert(stream.CurrentPosition == originalLength);
                        stream.CurrentGene++;
                        stream.CurrentPosition = 0;
                        gene.Dispose();

                        chain.Remove(gene);
                        chain.Add(gene);
                    }
                }

                if (stream.ReceivedLength >= stream.MaxStreamLength)
                {// Complete
                    this.DisposeInternal(NetResult.Completed);
                    goto Complete;
                }

                if (!active && remaining > 0)
                {// The peer stops sending to a closed connection, so the reader does not wait. The data that had arrived has been read.
                    return (NetResult.Closed, written);
                }

                // Work in quarters of the window: the sender does not have to wait for the space, and the reader is not resumed for every gene.
                // A closed connection reports nothing: the report would open the closed connection of the peer again.
                var quarter = Math.Max(1, chain.Capacity >> 2);
                receivePosition = active && chain.EndPosition - this.advertisedReceivePosition >= quarter ? this.AdvertiseReceivePositionInternal() : 0;
                if (remaining > 0)
                {
                    var requiredGenes = Math.Min(remaining, stream.MaxStreamLength - stream.ReceivedLength) / FollowingGeneFrame.MaxGeneLength;
                    this.readerPosition = stream.CurrentGene + (int)Math.Clamp(requiredGenes, 1, quarter);
                }
            }

            if (receivePosition > 0)
            {// The sender may be waiting for the space.
                this.Connection.SendReceivePosition(this.TransmissionId, receivePosition);
            }

            if (remaining == 0)
            {
                return (NetResult.Success, written);
            }

            // Wait for data arrival, disposal, or cancellation. The interval covers a terminal that stops without closing the connection.
            using (cancellationToken.UnsafeRegister(static x => ((StreamSignal)x!).Set(), signal))
            {
                await signal.Wait(NetConstants.StreamCheckIntervalMilliseconds).ConfigureAwait(false);
            }
        }

Complete:
        this.Connection.RemoveTransmission(this);
        return (NetResult.Completed, written);

Cancel:
        this.Connection.RemoveTransmission(this);
        return (NetResult.Canceled, written);
    }

    private static void QueueCallback(IResponseChannelInternal channel, NetResult result)
        => _ = Task.Run(() => channel.Invoke(result));

    private int AdvertiseReceivePositionInternal()
    {// using (this.lockObject.EnterScope())
        this.advertisedReceivePosition = this.genes is null ? 0 : this.genes.DataPositionListChain.EndPosition; // 0: Disposed (Canceled)
        return this.advertisedReceivePosition;
    }

    private async ValueTask<(NetResponse Response, bool Received)> WaitCore(Task<NetResponse> task, int timeoutInMilliseconds, CancellationToken cancellationToken)
    {// I don't think this is a smart approach, but...
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            if (task.IsCompletedSuccessfully)
            {
                return (task.Result, true);
            }

            if (!this.Connection.NetTerminal.IsActive)
            {// NetTerminal
                return (new(NetResult.Closed), false);
            }

            if (!this.Connection.IsActive)
            {// Connection
                return (new(NetResult.Closed), false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var interval = NetHelper.GetWaitInterval(started, timeoutInMilliseconds < 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(timeoutInMilliseconds));
            if (interval == TimeSpan.Zero)
            {// Timeout
                return (new(NetResult.Timeout), false);
            }

            await ((Task)task).WaitAsync(interval, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            // Completing a block disposes its genes before delivering the captured response task.
            // Actual disposal completes that task itself, so the mode alone must not abort this wait.
        }
    }
}
