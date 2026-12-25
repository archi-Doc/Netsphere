// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using Netsphere.Packet;

namespace Netsphere.Core;

/// <summary>
/// Identifies the internal lifecycle and transfer mode of a transmission.
/// </summary>
public enum NetTransmissionMode
{
    /// <summary>
    /// Nothing has been sent or received yet.
    /// </summary>
    Initial,

    /// <summary>
    /// A block that fits into a few packets.
    /// </summary>
    Burst,

    /// <summary>
    /// A block that is sent under flow control.
    /// </summary>
    Block,

    /// <summary>
    /// A stream.
    /// </summary>
    Stream,

    /// <summary>
    /// A stream whose end has been queued.
    /// </summary>
    StreamCompleted,

    /// <summary>
    /// The transmission has ended.
    /// </summary>
    Disposed,
}

[ValueLinkObject(Isolation = IsolationLevel.Serializable, Restricted = true)]
internal sealed partial class SendTransmission : IDisposable
{
    /* State transitions
     *  SendAndReceiveAsync (Client) : Initial -> Send/Receive Ack -> Receive -> Disposed
     *  SendAsync                   (Client) : Initial -> Send/Receive Ack -> tcs / Disposed
     *  (Server) : Initial -> Receive -> (Invoke) -> Disposed
     *  (Server) : Initial -> Receive -> (Invoke) -> Send/Receive Ack -> tcs / Disposed
     */

    [Link(Type = ChainType.LinkedList, Name = "AckedList")]
    public SendTransmission(Connection connection, uint transmissionId)
    {// lock (Connection.sendTransmissions.SyncObject)
        this.Connection = connection;
        this.TransmissionId = transmissionId;
        this.AckedMics = Mics.FastSystem;
    }

    #region FieldAndProperty

    public Connection Connection { get; }

    [Link(Primary = true, Type = ChainType.Unordered)]
    public uint TransmissionId { get; }

    public string TransmissionIdText
        => ((ushort)this.TransmissionId).ToString("x4");

    public NetTransmissionMode Mode
    {
        get => this.mode;
        private set => this.mode = value;
    }

    public int GeneSerialMax { get; private set; }

    internal bool IsDisposed
        => this.Mode == NetTransmissionMode.Disposed;

    internal TaskCompletionSource<NetResult>? SentTcs
        => this.sentTcs;

#pragma warning disable SA1401 // Fields should be private

    internal UnorderedLinkedList<SendTransmission>.Node? SendNode; // lock (ConnectionTerminal.SyncSend), kept for reuse while it is not in a list (Node.List is null).
    internal volatile int MaxReceivePosition;

    // internal UnorderedLinkedList<SendTransmission>.Node? AckedNode; // lock (Connection.sendTransmissions.SyncObject)
    internal long AckedMics;

#pragma warning restore SA1401 // Fields should be private

    private const int CongestionControlThreshold = 5;

    private readonly Lock lockObject = new();
    private volatile NetTransmissionMode mode;
    private SemaphoreSlim? streamSendLock;
    private TaskCompletionSource<NetResult>? sentTcs;
    private SendGene? gene0; // Gene 0
    private SendGene? gene1; // Gene 1
    private SendGene? gene2; // Gene 2
    private SendGene.GoshujinClass? genes; // Multiple genes
    private int sendGeneSerial;
    private StreamSignal? writerSignal;
    private bool knockAnswered; // Whether the peer has answered since the stream writer last knocked.
    private bool answered; // Whether the response to this request has started: the peer has received every gene, also those whose acknowledgement has not arrived yet.

    #endregion

    public void Dispose()
    {
        if (this.IsDisposed)
        {
            return;
        }

        this.Connection.RemoveTransmission(this);
        this.DisposeTransmission();
    }

    internal void DisposeTransmission()
    {
        using (this.lockObject.EnterScope())
        {
            this.DisposeInternal();
        }
    }

    internal void DisposeInternal()
    {// using (this.lockObject.EnterScope())
        // Console.WriteLine($"Dispose send transmission: {this.Connection.ToString()} {this.TransmissionIdText} {this.Mode.ToString()} {this.GeneSerialMax}");
        if (this.IsDisposed)
        {
            return;
        }

        this.Mode = NetTransmissionMode.Disposed;
        this.writerSignal?.Close();
        this.gene0?.Dispose(false, this.answered);
        this.gene1?.Dispose(false, this.answered);
        this.gene2?.Dispose(false, this.answered);
        if (this.genes is not null)
        {
            foreach (var x in this.genes)
            {
                x.DisposeMemory(this.answered);
            }

            this.genes = default; // this.genes.Clear();
        }

        if (this.sentTcs is not null)
        {
            this.sentTcs.SetResult(NetResult.Closed);
            this.sentTcs = null;
        }
    }

    internal async Task<NetResult> Wait(Task<NetResult> task, int timeoutInMilliseconds, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            if (task.IsCompletedSuccessfully)
            {
                return task.Result;
            }

            if (!this.Connection.NetTerminal.IsActive)
            {// NetTerminal
                return NetResult.Closed;
            }

            if (!this.Connection.IsActive)
            {// Connection
                return NetResult.Closed;
            }

            if (this.IsDisposed)
            {// Transmission
                return task.IsCompletedSuccessfully ? task.Result : NetResult.Closed;
            }

            if (cancellationToken.IsCancellationRequested)
            {// Report cancellation as a result, like the other stream operations, instead of throwing from SendStream.Complete.
                return NetResult.Canceled;
            }

            var interval = NetHelper.GetWaitInterval(started, timeoutInMilliseconds < 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(timeoutInMilliseconds));
            if (interval == TimeSpan.Zero)
            {
                return NetResult.Timeout;
            }

            await ((Task)task).WaitAsync(interval, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    internal ProcessSendResult ProcessSingleSend(NetSender netSender)
    {// lock (this.ConnectionTerminal.SyncSend)
        using (this.lockObject.EnterScope())
        {
            if (this.Mode == NetTransmissionMode.Burst)
            {
                if (this.gene0?.CurrentState == SendGene.State.Initial)
                {
                    if (!this.gene0.Send_NotThreadSafe(netSender, 0))
                    {// Cannot send
                        return ProcessSendResult.Complete;
                    }
                }

                if (this.gene1?.CurrentState == SendGene.State.Initial)
                {
                    if (!this.gene1.Send_NotThreadSafe(netSender, 1))
                    {// Cannot send
                        return ProcessSendResult.Complete;
                    }
                }

                if (this.gene2?.CurrentState == SendGene.State.Initial)
                {
                    if (!this.gene2.Send_NotThreadSafe(netSender, 2))
                    {// Cannot send
                        return ProcessSendResult.Complete;
                    }
                }

                return ProcessSendResult.Complete;
            }
            else if (this.genes is not null)
            {// Block or Stream
                while (this.sendGeneSerial < this.GeneSerialMax)
                {
                    if (this.genes.GeneSerialListChain.GetOrDefault(this.sendGeneSerial++) is { } gene)
                    {
                        if (gene.CurrentState == SendGene.State.Initial)
                        {
                            /*var doNotTransmit = false;//
                            if (gene.GeneSerial > 0 && gene.GeneSerial < 10)
                            {
                                if (this.skip19++ < 9)
                                {
                                    doNotTransmit = true;
                                }
                            }*/

                            if (!gene.Send_NotThreadSafe(netSender, 0))
                            {// Cannot send
                                return ProcessSendResult.Complete;
                            }

                            return this.sendGeneSerial >= this.GeneSerialMax ? ProcessSendResult.Complete : ProcessSendResult.Remaining;
                        }
                    }
                }

                return ProcessSendResult.Complete;
            }
            else
            {
                return ProcessSendResult.Complete;
            }
        }
    }

    internal NetResult SendBlock(uint dataKind, ulong dataId, BytePool.RentedMemory block, TaskCompletionSource<NetResult>? sentTcs)
    {
        using (this.lockObject.EnterScope())
        {
            if (this.Connection.IsClosedOrDisposed ||
                this.Mode != NetTransmissionMode.Initial)
            {
                return NetResult.Closed;
            }

            if (block.Length > this.Connection.Agreement.MaxBlockSize)
            {
                return NetResult.BlockSizeLimit;
            }

            var info = NetHelper.CalculateGene(block.Span.Length);
            this.Connection.UpdateLastEventMics();
            this.sentTcs = sentTcs;

            var span = block.Span;
            if (info.NumberOfGenes <= NetHelper.BurstGenes)
            {// Burst
                this.Mode = NetTransmissionMode.Burst;
                if (this.Connection.SendTransmissionsCount >= CongestionControlThreshold)
                {// Enable congestion control when the number of SendTransmissions exceeds the threshold.
                    this.Connection.CreateCongestionControl();
                }

                if (info.NumberOfGenes == 1)
                {// gene0
                    this.GeneSerialMax = info.NumberOfGenes;
                    this.gene0 = new(this);

                    this.CreateFirstPacket_Block(info.NumberOfGenes, dataKind, dataId, span, out var rentMemory);
                    this.gene0.SetSend(rentMemory);
                }
                else if (info.NumberOfGenes == 2)
                {// gene0, gene1
                    this.GeneSerialMax = info.NumberOfGenes;
                    this.gene0 = new(this);
                    this.gene1 = new(this);

                    this.CreateFirstPacket_Block(info.NumberOfGenes, dataKind, dataId, span.Slice(0, (int)info.FirstGeneSize), out var rentMemory);
                    this.gene0.SetSend(rentMemory);

                    span = span.Slice((int)info.FirstGeneSize);
                    Debug.Assert(span.Length == info.LastGeneSize);
                    this.CreateFollowingPacket(DataControl.Valid, 1, span, out rentMemory);
                    this.gene1.SetSend(rentMemory);
                }
                else
                {// gene0, gene1, gene2
                    Debug.Assert(info.NumberOfGenes == 3);
                    this.GeneSerialMax = info.NumberOfGenes;
                    this.gene0 = new(this);
                    this.gene1 = new(this);
                    this.gene2 = new(this);

                    this.CreateFirstPacket_Block(info.NumberOfGenes, dataKind, dataId, span.Slice(0, (int)info.FirstGeneSize), out var rentMemory);
                    this.gene0.SetSend(rentMemory);

                    span = span.Slice((int)info.FirstGeneSize);
                    this.CreateFollowingPacket(DataControl.Valid, 1, span.Slice(0, FollowingGeneFrame.MaxGeneLength), out rentMemory);
                    this.gene1.SetSend(rentMemory);

                    span = span.Slice(FollowingGeneFrame.MaxGeneLength);
                    Debug.Assert(span.Length == info.LastGeneSize);
                    this.CreateFollowingPacket(DataControl.Valid, 2, span, out rentMemory);
                    this.gene2.SetSend(rentMemory);
                }
            }
            else
            {// Multiple genes
                if (info.NumberOfGenes > this.Connection.Agreement.MaxBlockGenes)
                {
                    return NetResult.BlockSizeLimit;
                }

                this.Mode = NetTransmissionMode.Block;
                this.Connection.CreateCongestionControl();

                this.GeneSerialMax = info.NumberOfGenes;
                this.genes = new();
                this.genes.GeneSerialListChain.Resize(info.NumberOfGenes);

                var firstGene = new SendGene(this);
                this.CreateFirstPacket_Block(info.NumberOfGenes, dataKind, dataId, span.Slice(0, (int)info.FirstGeneSize), out var rentMemory);
                firstGene.SetSend(rentMemory);
                span = span.Slice((int)info.FirstGeneSize);
                firstGene.Goshujin = this.genes;
                this.genes.GeneSerialListChain.Add(firstGene);

                for (var i = 1; i < info.NumberOfGenes; i++)
                {
                    var size = (int)(i == info.NumberOfGenes - 1 ? info.LastGeneSize : FollowingGeneFrame.MaxGeneLength);
                    var gene = new SendGene(this);
                    this.CreateFollowingPacket(DataControl.Valid, i, span.Slice(0, size), out rentMemory);
                    gene.SetSend(rentMemory);

                    span = span.Slice(size);
                    gene.Goshujin = this.genes;
                    this.genes.GeneSerialListChain.Add(gene);
                }

                Debug.Assert(span.Length == 0);
            }
        }

        this.Connection.AddSend(this);

        return NetResult.Success;
    }

    internal NetResult SendStream(long maxLength)
    {
        using (this.lockObject.EnterScope())
        {
            if (this.Connection.IsClosedOrDisposed ||
                this.Mode != NetTransmissionMode.Initial)
            {
                return NetResult.Closed;
            }

            this.Connection.UpdateLastEventMics();
            this.Mode = NetTransmissionMode.Stream;
            this.streamSendLock = new(1, 1);
            this.Connection.CreateCongestionControl();
            this.sentTcs = new TaskCompletionSource<NetResult>(TaskCreationOptions.RunContinuationsAsynchronously);

            this.GeneSerialMax = 0;
            this.genes = new();

            var info = NetHelper.CalculateGene(Math.Min(maxLength, this.Connection.Agreement.StreamBufferSize));
            var bufferGenes = Math.Min(this.Connection.Agreement.StreamBufferGenes, info.NumberOfGenes + 1); // +1 for last complete gene.
            this.genes.GeneSerialListChain.Resize(bufferGenes);
            this.MaxReceivePosition = bufferGenes;
            this.writerSignal = new();
        }

        return NetResult.Success;
    }

    internal bool TrySendControl(SendStreamBase stream, DataControl dataControl)
    {
        if (!this.Connection.IsActive)
        {
            return false;
        }

        using (this.lockObject.EnterScope())
        {
            if (this.Mode != NetTransmissionMode.Stream)
            {
                return false;
            }

            var chain = this.genes?.GeneSerialListChain;
            if (chain is null)
            {
                return false;
            }

            if (this.GeneSerialMax >= this.MaxReceivePosition || !chain.CanAdd)
            {
                return false;
            }

            if (chain.Count == 0)
            {// The peer has acknowledged everything, so it is not responsible for the time spent idle.
                this.Connection.UpdateLastEventMics();
            }

            var gene = new SendGene(this);
            BytePool.RentedMemory rentMemory;
            if (this.GeneSerialMax == 0)
            {// First gene
                this.CreateFirstPacket_Stream(dataControl, 0, stream.DataId, ReadOnlySpan<byte>.Empty, out rentMemory);
            }
            else
            {// Following gene
                this.CreateFollowingPacket(dataControl, this.GeneSerialMax, ReadOnlySpan<byte>.Empty, out rentMemory);
            }

            gene.SetSend(rentMemory);
            gene.Goshujin = this.genes;
            chain.Add(gene);
            this.GeneSerialMax++;
            // Stream -> StreamCompleted
            this.Mode = NetTransmissionMode.StreamCompleted;
            this.writerSignal?.Set();
        }

        this.Connection.AddSend(this);
        return true;
    }

    internal async Task<NetResult> ProcessSend(SendStreamBase stream, DataControl dataControl, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        var gate = this.streamSendLock;
        if (gate is null)
        {
            return NetResult.Closed;
        }

        try
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return NetResult.Canceled;
        }

        try
        {
            return await this.ProcessSendCore(stream, dataControl, buffer, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Determines whether a gene that waits for its acknowledgement longer than the timeout counts as a lost packet.
    /// </summary>
    /// <param name="gene">The gene.</param>
    /// <returns><see langword="false"/> for all but one gene of a burst: the peer acknowledges a burst as a whole, so a single lost packet makes every gene wait.</returns>
    internal bool CountsAsLost(SendGene gene)
        => this.Mode != NetTransmissionMode.Burst || ReferenceEquals(gene, this.gene0 ?? this.gene1 ?? this.gene2);

    internal bool ProcessReceive_AckBurst()
    {// Returns true if the burst is a single gene that was sent again: another acknowledgement of it shows that the first datagram had arrived.
        using (this.lockObject.EnterScope())
        {
            if (this.Mode != NetTransmissionMode.Burst)
            {
                return false;
            }

            var resent = this.GeneSerialMax == 1 && this.gene0 is { SendCount: > 1 };
            this.ProcessReceive_AckBurstInternal();
            return resent;
        }
    }

    internal void ProcessReceive_AckBurstInternal()
    {// using (this.lockObject.EnterScope())
        if (NetConstants.LogLowLevelNet)
        {
            this.Connection.Logger.GetWriter(LogLevel.Debug)?.Write($"{this.Connection.ConnectionIdText} ReceiveAck Burst {this.GeneSerialMax}");
        }

        this.AcknowledgeBurstGene(ref this.gene0);
        this.AcknowledgeBurstGene(ref this.gene1);
        this.AcknowledgeBurstGene(ref this.gene2);

        /*if (sentCount != 0)
        {
            int rtt;
            if (sentCount == 1)
            {
                rtt = (int)(Mics.FastSystem - sentAccumulated);
            }
            else if (sentCount == 2)
            {
                rtt = (int)(Mics.FastSystem - (sentAccumulated >> 1));
            }
            else
            {
                rtt = (int)(Mics.FastSystem - (sentAccumulated / sentCount));
            }

            this.Connection.AddRtt(rtt);
            this.Connection.GetCongestionControl().AddRtt(rtt);
        }*/

        // Send transmission complete
        if (this.sentTcs is not null)
        {
            this.sentTcs.SetResult(NetResult.Success);
            this.sentTcs = null;
        }

        // Remove from sendTransmissions and dispose.
        this.Goshujin = null;
        this.DisposeInternal();
    }

    internal void ProcessReceive_AckBlock(int maxReceivePosition, int successiveReceivedPosition, scoped Span<byte> span, ushort numberOfPairs)
    {// using (SendTransmissions.lockObject.EnterScope())
        if (this.Mode == NetTransmissionMode.Disposed)
        {
            return;
        }

        var completeFlag = false;
        int lossPosition = -1;
        var maxRtt = 0; // The longest wait for an acknowledgement in this frame.
        var proofMics = 0L; // When the latest of the acknowledged genes was sent.
        using (this.lockObject.EnterScope())
        {
            // if (this.Mode == NetTransmissionMode.Burst)
            if (this.Mode == NetTransmissionMode.Initial || this.Mode == NetTransmissionMode.Disposed ||
                maxReceivePosition < 0 || successiveReceivedPosition < 0 || successiveReceivedPosition > this.GeneSerialMax ||
                span.Length < numberOfPairs * (sizeof(int) * 2))
            {
                return;
            }

            if (maxReceivePosition == 0 && successiveReceivedPosition == 0 && numberOfPairs == 0)
            {// The receiver has discarded the transmission before it received anything: this frame acknowledges nothing.
                if (this.Mode == NetTransmissionMode.Stream)
                {// The next operation of the writer is canceled by the closed window. It can be late, and the genes would keep the window of the connection full until then.
                    this.MaxReceivePosition = 0;
                    this.ReleaseGenes();
                    this.SignalWriter();
                }
                else
                {
                    this.DiscardedByReceiver();
                }

                return;
            }

            if (this.genes is null)
            {// Older peers may acknowledge a completed burst with individual block ranges.
                var acknowledged = (1 << successiveReceivedPosition) - 1;
                while (numberOfPairs-- > 0)
                {
                    var startGene = BitConverter.ToInt32(span);
                    var endGene = BitConverter.ToInt32(span.Slice(sizeof(int)));
                    span = span.Slice(sizeof(int) * 2);
                    if (startGene < 0 || startGene >= this.GeneSerialMax || endGene <= startGene || endGene > this.GeneSerialMax)
                    {
                        continue;
                    }

                    acknowledged |= ((1 << endGene) - 1) & ~((1 << startGene) - 1);
                }

                if ((acknowledged & 1) != 0)
                {
                    this.AcknowledgeBurstGene(ref this.gene0);
                }

                if ((acknowledged & 2) != 0)
                {
                    this.AcknowledgeBurstGene(ref this.gene1);
                }

                if ((acknowledged & 4) != 0)
                {
                    this.AcknowledgeBurstGene(ref this.gene2);
                }

                if (this.gene0 is null && this.gene1 is null && this.gene2 is null)
                {
                    this.ProcessReceive_AckBurstInternal();
                }

                return;
            }

            this.UpdateReceiveWindow(maxReceivePosition);

            var chain = this.genes.GeneSerialListChain;
            // [chain.StartPosition, successiveReceivedPosition)
            for (int i = chain.StartPosition, end = Math.Min(successiveReceivedPosition, chain.EndPosition); i < end; i++)
            {
                if (chain.GetOrDefault(i) is { } gene)
                {
                    this.AcknowledgeGene(gene, ref maxRtt, ref proofMics);
                }
            }

            while (numberOfPairs-- > 0)
            {
                var startGene = BitConverter.ToInt32(span);
                span = span.Slice(sizeof(int));
                var endGene = BitConverter.ToInt32(span);
                span = span.Slice(sizeof(int));

                if (startGene < 0 || startGene >= this.GeneSerialMax ||
                    endGene <= startGene || endGene > this.GeneSerialMax)
                {
                    continue;
                }

                // NetTransmissionMode.Block
                if (NetConstants.LogLowLevelNet)
                {
                    this.Connection.Logger.GetWriter(LogLevel.Debug)?.Write($"{this.Connection.ConnectionIdText} ReceiveAck {startGene} - {endGene - 1}");
                }

                // Console.WriteLine($"ReceiveCapacity {receiveCapacity}");
                if (startGene < successiveReceivedPosition)
                {
                    startGene = successiveReceivedPosition;
                }

                // [startGene, endGene)
                for (int i = Math.Max(startGene, chain.StartPosition), end = Math.Min(endGene, chain.EndPosition); i < end; i++)
                {
                    if (chain.GetOrDefault(i) is { } gene)
                    {
                        this.AcknowledgeGene(gene, ref maxRtt, ref proofMics);
                    }
                }

                if (endGene - chain.StartPosition > 3)
                {// Loss detection: Packet Threshold kPacketThreshold 3 (RFC5681, RFC6675)
                    // The ranges are not sorted, since a resent gene arrives between new ones. The highest range decides.
                    lossPosition = Math.Max(lossPosition, startGene);
                }

                /*else if (dif >= 1)
                {// Time Threshold
                    var threshold = (Math.Max(this.Connection.SmoothedRtt, this.Connection.LatestRtt) * 9) >> 3;
                    if (chain.StartPosition > 0 &&
                        chain.GetOrDefault(chain.StartPosition - 1) is { } g1 &&
                        (Mics.FastSystem - g1.SentMics) > threshold)
                    {
                        if (startGene > lossPosition)
                        {
                            lossPosition = startGene;
                        }
                    }
                    else if (chain.GetOrDefault(chain.StartPosition) is { } g2 &&
                        (Mics.FastSystem - g2.SentMics) > threshold)
                    {
                        if (startGene > lossPosition)
                        {
                            lossPosition = startGene;
                        }
                    }
                }*/
            }

            if (maxRtt > 0)
            {
                this.Connection.AddAckFrameRtt(maxRtt);
            }

            if (this.Mode == NetTransmissionMode.Block)
            {
                completeFlag = this.genes.GeneSerialListChain.Count == 0;
                if (!completeFlag && maxReceivePosition == 0)
                {// The receiver has discarded the block. A receiver that has received everything reports 0 too, so the completion is checked first.
                    this.DiscardedByReceiver();
                    return;
                }
            }
            else if (this.Mode == NetTransmissionMode.StreamCompleted)
            {
                completeFlag = this.genes.GeneSerialListChain.StartPosition >= this.GeneSerialMax;
                if (!completeFlag && maxReceivePosition == 0 && this.Connection.IsServer)
                {// The reader of the response gave up: its transmission acknowledges every gene without keeping it, and the rest of the stream would be sent for nothing.
                    // A request (client side) is still sent to the end, because the server may respond without reading it.
                    this.DiscardedByReceiver();
                    return;
                }
            }

            if (lossPosition >= 0)
            {// Loss detected
                var startPosition = chain.StartPosition;

                if (NetConstants.LogLowLevelNet)
                {
                    this.Connection.Logger.GetWriter(LogLevel.Debug)?.Write($"Loss detected Start: {startPosition} Loss: {lossPosition} In-flight: {this.Connection.GetCongestionControl().NumberInFlight}");
                }

                // The genes above a gap were sent after the gene in the gap, as long as that gene was sent once.
                // A resent gene is lost again only if a gene that was sent after it has been acknowledged: every acknowledgement repeats the ranges above the gap, and those genes are older than the resent one.
                var resentLimit = proofMics - (this.Connection.MinimumRtt >> 2);
                for (int i = startPosition, end = Math.Min(lossPosition, chain.EndPosition); i < end; i++)
                {
                    if (chain.GetOrDefault(i) is { } gene)
                    {
                        using (gene.CongestionControl.SyncObject.EnterScope())
                        {// The state and the time are changed under this lock when the gene is sent.
                            if (gene.CurrentState == SendGene.State.Sent || gene.SentMics < resentLimit)
                            {
                                gene.CongestionControl.LossDetected(gene);
                            }
                        }
                    }
                }
            }

            if (completeFlag)
            {// Send transmission complete
                if (this.sentTcs is not null)
                {
                    this.sentTcs.SetResult(NetResult.Success);
                    this.sentTcs = null;
                }

                // Remove from sendTransmissions and dispose.
                this.Goshujin = null;
                this.DisposeInternal();
            }
            else
            {
                this.SignalWriter();
            }
        }
    }

    /*internal void SendStreamFrame(StreamFrameType streamFrameType)
    {
        Debug.Assert(this.Mode == NetTransmissionMode.Stream);

        Span<byte> frame = stackalloc byte[StreamFrame.Length];
        var span = frame;
        BitConverter.TryWriteBytes(span, (ushort)FrameType.Stream);
        span = span.Slice(sizeof(ushort));
        BitConverter.TryWriteBytes(span, this.TransmissionId);
        span = span.Slice(sizeof(uint));
        BitConverter.TryWriteBytes(span, (ushort)streamFrameType);
        span = span.Slice(sizeof(ushort));
        this.Connection.SendPriorityFrame(frame);

        this.Mode = NetTransmissionMode.StreamCompleted;
    }*/

    internal bool ProcessReceive_KnockResponse(int maxReceivePosition)
    {// Returns true if this is a stream transmission and the receiver still has a live window (0 means the receiver disposed it).
        using (this.lockObject.EnterScope())
        {
            if (maxReceivePosition >= 0 && (this.Mode == NetTransmissionMode.Stream || this.Mode == NetTransmissionMode.StreamCompleted))
            {
                if (maxReceivePosition > 0)
                {
                    Volatile.Write(ref this.knockAnswered, true);
                }

                this.UpdateReceiveWindow(maxReceivePosition);
                this.SignalWriter();
                return maxReceivePosition > 0;
            }

            return false;
        }
    }

    internal bool ProcessReceive_Response()
    {// using (SendTransmissions.lockObject.EnterScope())
        // The response shows that the request has arrived, although its acknowledgement may come later, after this transmission has been released.
        // Like an acknowledgement it ends the backoff, but it is not a round-trip sample, because it includes the time of the handler.
        // Returns true if the request is a single gene that was sent again: the acknowledgements that arrive after it has been released show whether the peer received it twice.
        var resent = false;
        using (this.lockObject.EnterScope())
        {
            // The caller releases the request with the response, which often arrives before the acknowledgement: the peer delays the latter if the agreement allows many transmissions.
            // The genes are counted as delivered then. Otherwise the window would hardly grow, and the few losses would look like a high ratio. The response to a stream can start before its end.
            this.answered = this.Mode is NetTransmissionMode.Burst or NetTransmissionMode.Block;
            if (this.Mode == NetTransmissionMode.Burst && (this.gene0 ?? this.gene1 ?? this.gene2) is not null)
            {
                var sendCount = 0;
                var sentMics = 0L;
                if (Sent(this.gene0) && Sent(this.gene1) && Sent(this.gene2))
                {
                    this.Connection.ProcessAcknowledged(sendCount, sentMics, false);
                    resent = sendCount > 1 && this.GeneSerialMax == 1;
                }

                bool Sent(SendGene? gene)
                {
                    if (gene is not null)
                    {
                        if (gene.SendCount == 0)
                        {
                            return false;
                        }

                        sendCount = Math.Max(sendCount, gene.SendCount);
                        sentMics = Math.Max(sentMics, gene.SentMics);
                    }

                    return true;
                }
            }
        }

        return resent;
    }

    internal void ProcessReceive_RepeatedRequest()
    {// using (SendTransmissions.lockObject.EnterScope())
        // The client has sent the request again, so it had not received this response then.
        // A gene that was sent more than a round trip before would have arrived by that time: it is lost, and it is sent again without waiting for the timeout.
        // A later gene may still be on its way (the request was sent again before the response left, or the network delivered the request twice).
        using (this.lockObject.EnterScope())
        {
            if (this.Mode == NetTransmissionMode.Burst)
            {
                var limitMics = Mics.FastSystem - this.Connection.SmoothedRtt;
                LossDetected(this.gene0, limitMics);
                LossDetected(this.gene1, limitMics);
                LossDetected(this.gene2, limitMics);
            }
        }

        static void LossDetected(SendGene? gene, long limitMics)
        {
            if (gene is not null)
            {
                using (gene.CongestionControl.SyncObject.EnterScope())
                {// The time is changed under this lock when the gene is sent again.
                    if (gene.SentMics < limitMics)
                    {
                        gene.CongestionControl.LossDetected(gene);
                    }
                }
            }
        }
    }

    private void AcknowledgeGene(SendGene gene, ref int maxRtt, ref long proofMics)
    {// using (this.lockObject.EnterScope())
        // An acknowledgement of a resent gene may belong to an earlier datagram, unless it arrives later than the shortest round trip after the last one.
        var sentMics = gene.SentMics;
        if (sentMics > proofMics &&
            (gene.CurrentState == SendGene.State.Sent || Mics.FastSystem - sentMics >= this.Connection.MinimumRtt))
        {
            proofMics = sentMics;
        }

        var resent = gene.SendCount > 1;
        if (gene.Dispose(true) is { } rtt)
        {// Exclude resent genes as they do not allow for accurate RTT measurement.
            this.Connection.AddRtt(rtt);
            gene.CongestionControl.AddRtt(rtt);
            if (rtt > maxRtt)
            {
                maxRtt = rtt;
            }
        }
        else if (resent)
        {// Whichever datagram of a resent gene was acknowledged, its round trip took at least the time since the last one, so the timeout must not be shorter.
            // Otherwise, after the delay of the path has grown, every gene is sent again before its acknowledgement arrives, and no round trip is measured.
            var wait = (int)Math.Clamp(Mics.FastSystem - sentMics, 0, int.MaxValue);
            if (wait > maxRtt)
            {
                maxRtt = wait;
            }
        }
    }

    private void DiscardedByReceiver()
    {// using (this.lockObject.EnterScope())
        // The receiver gave up (timeout or cancellation) and ignores the genes. Resending them would only keep the window of the connection full.
        if (this.sentTcs is not null)
        {
            this.sentTcs.SetResult(NetResult.Canceled);
            this.sentTcs = null;
        }

        // Remove from sendTransmissions and dispose.
        this.Goshujin = null;
        this.DisposeInternal();
    }

    private void ReleaseGenes()
    {// using (this.lockObject.EnterScope())
        if (this.genes?.GeneSerialListChain is { } chain)
        {
            for (int i = chain.StartPosition, end = chain.EndPosition; i < end; i++)
            {
                chain.GetOrDefault(i)?.Dispose(false);
            }
        }
    }

    private void AcknowledgeBurstGene(ref SendGene? gene)
    {
        if (gene is not null)
        {
            if (gene.Dispose(true) is { } rtt)
            {// Exclude resent genes as they do not allow for accurate RTT measurement.
                this.Connection.AddRtt(rtt);
                gene.CongestionControl.AddRtt(rtt);
            }

            gene = null;
        }
    }

    private void UpdateReceiveWindow(int maxReceivePosition)
    {
        if (this.MaxReceivePosition != 0 || this.Mode == NetTransmissionMode.Block)
        {
            this.MaxReceivePosition = maxReceivePosition == 0 ? 0 : Math.Max(this.MaxReceivePosition, maxReceivePosition);
        }
    }

    private void SignalWriter()
    {// using (this.lockObject.EnterScope())
        if (this.MaxReceivePosition == 0 ||
            (this.GeneSerialMax < this.MaxReceivePosition && this.genes?.GeneSerialListChain.CanAdd == true))
        {// The receiver disposed the stream, or both the receive window and the local buffer have space.
            this.writerSignal?.Set();
        }
    }

    private async ValueTask<NetResult> ProcessSendCore(SendStreamBase stream, DataControl dataControl, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        if (buffer.Length > stream.RemainingLength)
        {
            return NetResult.StreamLengthLimit;
        }

        if (this.Mode != NetTransmissionMode.Stream)
        {
            // return this.Mode == NetTransmissionMode.StreamCompleted ? NetResult.Completed : NetResult.Closed;
            if (this.Mode == NetTransmissionMode.StreamCompleted)
            {
                return buffer.Length == 0 ? NetResult.Success : NetResult.Completed;
            }
            else
            {
                return NetResult.Closed;
            }
        }

        if (buffer.IsEmpty && dataControl == DataControl.Valid)
        {// Nothing to send: an empty gene would only consume a window slot and a packet.
            return NetResult.Success;
        }

        if (this.writerSignal is not { } signal)
        {
            return NetResult.Closed;
        }

        // The answer to a knock is the only sign of life while the window is full, and a lost exchange is noticed only one interval later.
        // So knock at least four times within the transmission timeout: after an exchange was lost at the longest interval, half of the timeout remains for the short intervals.
        var maxDelay = (int)Math.Clamp(this.Connection.Agreement.TransmissionTimeout.TotalMilliseconds / 4, 1, NetConstants.MaxSendStreamDelayMilliseconds);
        var initialDelay = Math.Min(NetConstants.InitialSendStreamDelayMilliseconds, Math.Max(1, maxDelay >> 1));
        var addSend = false;
        var sendKnock = true;
        var unanswered = false; // The previous knock was not answered.
        var delay = initialDelay;
        while (true)
        {
            var knocked = false;
            if (cancellationToken.IsCancellationRequested)
            {
                return NetResult.Canceled;
            }

            if (this.Mode == NetTransmissionMode.StreamCompleted)
            {
                return buffer.IsEmpty ? NetResult.Success : NetResult.Completed;
            }

            if (this.IsDisposed)
            {
                return NetResult.Closed;
            }

            if (!this.Connection.IsActive)
            {
                return NetResult.Closed;
            }

            if (this.MaxReceivePosition == 0)
            {// MaxReceivePosition becomes 0 if the server's ReceiveTransmission is disposed.
                return NetResult.Canceled;
            }
            else if (sendKnock && this.GeneSerialMax >= this.MaxReceivePosition)
            {
                Volatile.Write(ref this.knockAnswered, false);
                knocked = true;
                this.Connection.SendKnockFrame(this.TransmissionId);
            }

            using (this.lockObject.EnterScope())
            {
                if (this.Mode != NetTransmissionMode.Stream)
                {
                    // return this.Mode == NetTransmissionMode.StreamCompleted ? NetResult.Completed : NetResult.Closed;
                    if (this.Mode == NetTransmissionMode.StreamCompleted)
                    {
                        return buffer.Length == 0 ? NetResult.Success : NetResult.Completed;
                    }
                    else
                    {
                        return NetResult.Closed;
                    }
                }

                var chain = this.genes?.GeneSerialListChain;
                if (chain is null)
                {
                    return NetResult.Closed;
                }

                while (this.GeneSerialMax < this.MaxReceivePosition &&
                    chain.CanAdd)
                {
                    if (chain.Count == 0)
                    {// The peer has acknowledged everything, so it is not responsible for the time spent idle.
                        this.Connection.UpdateLastEventMics();
                    }

                    // Debug.Assert(chain.CanAdd); // Consumed < items.Length;
                    int size;
                    var gene = new SendGene(this);
                    BytePool.RentedMemory rentMemory;
                    if (this.GeneSerialMax == 0)
                    {// First gene
                        size = Math.Min(buffer.Length, FirstGeneFrame.MaxGeneLength);
                        this.CreateFirstPacket_Stream(dataControl, stream.RemainingLength, stream.DataId, buffer.Slice(0, size).Span, out rentMemory);
                    }
                    else
                    {// Following gene
                        if (stream.RemainingLength > FollowingGeneFrame.MaxGeneLength)
                        {
                            size = Math.Min(buffer.Length, FollowingGeneFrame.MaxGeneLength);
                        }
                        else
                        {
                            size = Math.Min(buffer.Length, (int)stream.RemainingLength);
                        }

                        this.CreateFollowingPacket(dataControl, this.GeneSerialMax, buffer.Slice(0, size).Span, out rentMemory);
                    }

                    // Console.WriteLine($"packet: {size}");
                    gene.SetSend(rentMemory);
                    gene.Goshujin = this.genes;
                    chain.Add(gene);
                    addSend = true;
                    delay = initialDelay;
                    unanswered = false;
                    Debug.Assert(gene.GeneSerial == this.GeneSerialMax);

                    buffer = buffer.Slice(size);
                    this.GeneSerialMax++;
                    stream.RemainingLength -= size;
                    stream.SentLength += size;
                    if (stream.RemainingLength == 0 ||
                        dataControl == DataControl.Complete ||
                        dataControl == DataControl.Cancel)
                    {// Complete or Cancel
                        this.Mode = NetTransmissionMode.StreamCompleted;
                        goto Exit;
                    }
                    else if (buffer.Length == 0)
                    {
                        goto Exit;
                    }
                }
            }

            // AddSend
            if (addSend)
            {
                addSend = false;
                this.Connection.AddSend(this);
            }

            // Both the peer's receive window and the local ACK buffer can be full.
            // A KnockResponse may advance the former before ACKs release the latter.
            using (cancellationToken.UnsafeRegister(static x => ((StreamSignal)x!).Set(), signal))
            {
                sendKnock = !await signal.Wait(delay).ConfigureAwait(false);
            }

            if (sendKnock)
            {// No progress: the window update may have been lost, so ask for it again.
                // An answer with an unchanged window shows a slow reader, and the interval grows. A knock without an answer shows nothing about the reader:
                // the knock or its answer was lost. The first one starts again with the short interval, because the answer is the only sign of life while the window is full,
                // and a few lost exchanges at the longest interval would close the connection.
                // The first answer after that starts with the short interval as well: the interval that has grown while nothing was answered says nothing about the reader.
                var answered = !knocked || Volatile.Read(ref this.knockAnswered);
                delay = (answered == unanswered) ? initialDelay : Math.Min(delay << 1, maxDelay);
                unanswered = !answered;
                if (this.Connection.CloseIfTransmissionHasTimedOut())
                {
                    return NetResult.Closed;
                }
            }
        }

Exit: // At least one gene has been added.
        this.Connection.AddSend(this);
        return NetResult.Success;
    }

    private void CreateFirstPacket_Block(int totalGene, uint dataKind, ulong dataId, ReadOnlySpan<byte> block, out BytePool.RentedMemory rentMemory)
    {
        Debug.Assert(block.Length <= FirstGeneFrame.MaxGeneLength);

        // FirstGeneFrameCode
        Span<byte> frameHeader = stackalloc byte[FirstGeneFrame.Length];
        var span = frameHeader;

        BitConverter.TryWriteBytes(span, (ushort)FrameType.FirstGene); // Frame type
        span = span.Slice(sizeof(ushort));

        BitConverter.TryWriteBytes(span, (ushort)TransmissionMode.Block); // TransmissionMode
        span = span.Slice(sizeof(ushort));

        BitConverter.TryWriteBytes(span, this.TransmissionId); // TransmissionId
        span = span.Slice(sizeof(uint));

        BitConverter.TryWriteBytes(span, (ushort)DataControl.Valid); // DataControl
        span = span.Slice(sizeof(ushort));

        BitConverter.TryWriteBytes(span, this.Connection.RttHint); // Rtt hint
        span = span.Slice(sizeof(int));

        BitConverter.TryWriteBytes(span, totalGene); // TotalGene
        span = span.Slice(sizeof(int));

        BitConverter.TryWriteBytes(span, dataKind); // Data kind
        span = span.Slice(sizeof(uint));

        BitConverter.TryWriteBytes(span, dataId); // Data id
        span = span.Slice(sizeof(ulong));

        Debug.Assert(span.Length == 0);
        this.Connection.CreatePacket(frameHeader, block, out rentMemory);
    }

    private void CreateFirstPacket_Stream(DataControl dataControl, long maxStreamLength, ulong dataId, ReadOnlySpan<byte> block, out BytePool.RentedMemory rentMemory)
    {
        Debug.Assert(block.Length <= FirstGeneFrame.MaxGeneLength);

        // FirstGeneFrameCode
        Span<byte> frameHeader = stackalloc byte[FirstGeneFrame.Length];
        var span = frameHeader;

        BitConverter.TryWriteBytes(span, (ushort)FrameType.FirstGene); // Frame type
        span = span.Slice(sizeof(ushort));

        BitConverter.TryWriteBytes(span, (ushort)TransmissionMode.Stream); // TransmissionMode
        span = span.Slice(sizeof(ushort));

        BitConverter.TryWriteBytes(span, this.TransmissionId); // TransmissionId
        span = span.Slice(sizeof(uint));

        BitConverter.TryWriteBytes(span, (ushort)dataControl); // DataControl
        span = span.Slice(sizeof(ushort));

        BitConverter.TryWriteBytes(span, this.Connection.RttHint); // Rtt hint
        span = span.Slice(sizeof(int));

        BitConverter.TryWriteBytes(span, maxStreamLength); // MaxStreamLength
        span = span.Slice(sizeof(long));

        BitConverter.TryWriteBytes(span, dataId); // Data id
        span = span.Slice(sizeof(ulong));

        Debug.Assert(span.Length == 0);
        this.Connection.CreatePacket(frameHeader, block, out rentMemory);
    }

    private void CreateFollowingPacket(DataControl dataControl, int dataPosition, ReadOnlySpan<byte> block, out BytePool.RentedMemory rentMemory)
    {
        Debug.Assert(block.Length <= FollowingGeneFrame.MaxGeneLength);

        // FollowingGeneFrameCode
        Span<byte> frameHeader = stackalloc byte[FollowingGeneFrame.Length];
        var span = frameHeader;

        BitConverter.TryWriteBytes(span, (ushort)FrameType.FollowingGene); // Frame type
        span = span.Slice(sizeof(ushort));

        BitConverter.TryWriteBytes(span, this.TransmissionId); // TransmissionId
        span = span.Slice(sizeof(uint));

        BitConverter.TryWriteBytes(span, (ushort)dataControl); // DataControl
        span = span.Slice(sizeof(ushort));

        BitConverter.TryWriteBytes(span, dataPosition); // DataPosition
        span = span.Slice(sizeof(int));

        Debug.Assert(span.Length == 0);
        this.Connection.CreatePacket(frameHeader, block, out rentMemory);
    }
}
