// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Netsphere.Packet;

namespace Netsphere.Core;

internal partial class AckBuffer
{
    internal readonly struct ReceiveTransmissionAndAckGene
    {
        public ReceiveTransmissionAndAckGene(ReceiveTransmission transmission, Queue<int> ackGene)
        {
            this.ReceiveTransmission = transmission;
            this.AckGene = ackGene;
        }

        public readonly ReceiveTransmission ReceiveTransmission;
        public readonly Queue<int> AckGene;
    }

    public AckBuffer(ConnectionTerminal connectionTerminal)
    {
        this.connectionTerminal = connectionTerminal;
        this.logger = connectionTerminal.LogUnit.RootLogService.GetLogger<AckBuffer>();
    }

    #region FieldAndProperty

    private readonly ConnectionTerminal connectionTerminal;
    private readonly ILogger logger;
    private readonly Queue<int> burst = new(); // Always empty: it stands for a burst.
    private readonly Queue<int> repeatedBurst = new(); // Always empty: it stands for a burst that the previous frame has acknowledged.

    private readonly Lock lockObject = new();
    private readonly Queue<Connection> connectionQueue = new();
    private readonly Queue<Queue<ReceiveTransmissionAndAckGene>> freeAckQueue = new();
    private readonly ConcurrentQueue<Queue<int>> freeAckGene = new();

    #endregion

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AckBurst(Connection connection, ReceiveTransmission receiveTransmission)
    {
        if (NetConstants.LogLowLevelNet)
        {
            this.logger.GetWriter(LogLevel.Debug)?.Write($"AckBurst {this.connectionTerminal.NetTerminal.NetTerminalString} to {connection.DestinationEndpoint.ToString()} {receiveTransmission.TransmissionId}");
        }

        using (this.lockObject.EnterScope())
        {
            var ackQueue = connection.AckQueue;
            if (ackQueue is null)
            {
                this.freeAckQueue.TryDequeue(out ackQueue); // Reuse the queued queue.
                ackQueue ??= new();

                connection.AckMics = Mics.FastSystem + NetConstants.AckDelayMics;
                connection.AckQueue = ackQueue;
                this.connectionQueue.Enqueue(connection);
            }

            var ackGene = receiveTransmission.AckGene;
            if (ackGene is null || ackGene == this.repeatedBurst)
            {// Also if the acknowledgement of an earlier datagram is only waiting to be repeated: each datagram gets its own one, which tells the sender whether its timeout is too short.
                receiveTransmission.AckGene = this.burst;
                ackQueue.Enqueue(new(receiveTransmission, this.burst));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AckBlock(Connection connection, ReceiveTransmission receiveTransmission, int geneSerial)
    {
        if (NetConstants.LogLowLevelNet)
        {
            this.logger.GetWriter(LogLevel.Debug)?.Write($"{connection.ConnectionIdText} AckBlock to {connection.DestinationEndpoint.ToString()} {receiveTransmission.TransmissionId}-{geneSerial}");
        }

        using (this.lockObject.EnterScope())
        {
            var ackQueue = connection.AckQueue;
            if (ackQueue is null)
            {
                this.freeAckQueue.TryDequeue(out ackQueue); // Reuse the queued queue.
                ackQueue ??= new();

                connection.AckMics = Mics.FastSystem + NetConstants.AckDelayMics;
                connection.AckQueue = ackQueue;
                this.connectionQueue.Enqueue(connection);
            }

            var ackGene = receiveTransmission.AckGene;
            if (ackGene is null)
            {
                this.freeAckGene.TryDequeue(out ackGene); // Reuse the queued queue.
                ackGene ??= new();

                receiveTransmission.AckGene = ackGene;
                ackQueue.Enqueue(new(receiveTransmission, ackGene));
            }

            if (ackGene != this.burst && ackGene != this.repeatedBurst)
            {
                ackGene.Enqueue(geneSerial);
                connection.AckRepeat = true;
            }
        }
    }

    /// <summary>
    /// Queues an acknowledgement without a gene for a transmission that the receiver has discarded.<br/>
    /// It reports the receive position 0, which tells the sender to stop.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="receiveTransmission">The discarded transmission.</param>
    /// <returns><see langword="false"/> if an acknowledgement of the transmission is already waiting, which reports the same position.</returns>
    public bool AckDiscarded(Connection connection, ReceiveTransmission receiveTransmission)
    {
        using (this.lockObject.EnterScope())
        {
            if (receiveTransmission.AckGene is not null)
            {
                return false;
            }

            var ackQueue = connection.AckQueue;
            if (ackQueue is null)
            {
                this.freeAckQueue.TryDequeue(out ackQueue); // Reuse the queued queue.
                ackQueue ??= new();

                connection.AckMics = Mics.FastSystem + NetConstants.AckDelayMics;
                connection.AckQueue = ackQueue;
                this.connectionQueue.Enqueue(connection);
            }

            this.freeAckGene.TryDequeue(out var ackGene); // Reuse the queued queue.
            ackGene ??= new();

            receiveTransmission.AckGene = ackGene;
            ackQueue.Enqueue(new(receiveTransmission, ackGene));
            return true;
        }
    }

    public void ProcessSend(NetSender netSender)
    {
        Connection? connection = default;
        Queue<ReceiveTransmissionAndAckGene>? ackQueue = default;

        while (true)
        {
            using (this.lockObject.EnterScope())
            {
                if (ackQueue is not null)
                {
                    this.freeAckQueue.Enqueue(ackQueue);
                    ackQueue = default;
                }

                if (!netSender.CanSend)
                {
                    return;
                }

                this.connectionQueue.TryPeek(out connection);
                if (connection is not null && Mics.FastSystem > connection.AckMics)
                {
                    this.connectionQueue.Dequeue();
                    ackQueue = connection.AckQueue!;
                    Queue<ReceiveTransmissionAndAckGene>? repeatQueue = default;
                    if (connection.AckRepeat || ackQueue.Count > 1)
                    {// The frame reports genes of a block or a stream. If it is lost and no further gene arrives, the sender learns nothing until its timeout, and then sends the genes again that have arrived.
                        // So the state of these transmissions is reported once more after the delay, together with the genes that arrive until then.
                        // The same applies to a frame that acknowledges several bursts: a single lost packet would look like the loss of all of them. A frame with one burst is not worth another one.
                        this.freeAckQueue.TryDequeue(out repeatQueue); // Reuse the queued queue.
                        repeatQueue ??= new();
                    }

                    connection.AckRepeat = false;
                    foreach (var x in ackQueue)
                    {
                        if (repeatQueue is not null && x.AckGene == this.burst)
                        {
                            x.ReceiveTransmission.AckGene = this.repeatedBurst;
                            repeatQueue.Enqueue(new(x.ReceiveTransmission, this.repeatedBurst));
                        }
                        else if (repeatQueue is null || x.AckGene.Count == 0)
                        {// Not reported once more: a burst that this frame repeats, a transmission that was discarded, and a transmission without a new gene, for which this frame is the repetition.
                            // Otherwise every transmission would stay in the frames of the connection for as long as a gene of any transmission arrives.
                            x.ReceiveTransmission.AckGene = default;
                        }
                        else
                        {
                            this.freeAckGene.TryDequeue(out var ackGene); // Reuse the queued queue.
                            ackGene ??= new();
                            x.ReceiveTransmission.AckGene = ackGene;
                            repeatQueue.Enqueue(new(x.ReceiveTransmission, ackGene));
                        }
                    }

                    if (repeatQueue is { Count: 0 })
                    {// Nothing is reported once more.
                        this.freeAckQueue.Enqueue(repeatQueue);
                        repeatQueue = default;
                    }

                    if (repeatQueue is null)
                    {
                        connection.AckMics = 0;
                        connection.AckQueue = default;
                    }
                    else
                    {
                        connection.AckMics = Mics.FastSystem + NetConstants.AckDelayMics;
                        connection.AckQueue = repeatQueue;
                        this.connectionQueue.Enqueue(connection);
                    }
                }
            }

            // To shorten the acquisition time of the exclusive lock, temporarily release the lock.

            if (connection is null || ackQueue is null)
            {
                break;
            }

            this.ProcessAck(netSender, connection, ackQueue);
        }
    }

    private void ProcessAck(NetSender netSender, Connection connection, Queue<ReceiveTransmissionAndAckGene> ackQueue)
    {
        const int maxLength = PacketHeader.MaxFrameLength - 2;

        BytePool.RentedArray? rentArray = default;
        Span<byte> span = default;

        while (ackQueue.TryDequeue(out var item))
        {
NewPacket:
            if (rentArray is not null && span.Length < AckFrame.Margin)
            {// Send the packet when the remaining length falls below the margin.
                Send(maxLength - span.Length);
            }

            if (rentArray is null)
            {// Prepare
                // ProtectedPacketCode
                rentArray = PacketPool.Rent();
                span = rentArray.AsSpan(PacketHeader.Length + ProtectedPacket.Length + 2, maxLength); // PacketHeader, FrameType, NumberOfBurst, NumberOfBlock
            }

            var ackGene = item.AckGene;
            if (ackGene == this.burst || ackGene == this.repeatedBurst)
            {// Burst
                BitConverter.TryWriteBytes(span, ackGene == this.burst ? AckFrame.Burst : AckFrame.RepeatedBurst); // 4 bytes
                span = span.Slice(sizeof(int));
                BitConverter.TryWriteBytes(span, item.ReceiveTransmission.TransmissionId); // 4 bytes
                span = span.Slice(sizeof(uint));
            }
            else
            {// Block/Stream
                int maxReceivePosition = item.ReceiveTransmission.AdvertiseReceivePosition();
                int successiveReceivedPosition = item.ReceiveTransmission.SuccessiveReceivedPosition;

                BitConverter.TryWriteBytes(span, maxReceivePosition); // 4 bytes
                span = span.Slice(sizeof(int));
                BitConverter.TryWriteBytes(span, item.ReceiveTransmission.TransmissionId); // 4 bytes
                span = span.Slice(sizeof(uint));
                BitConverter.TryWriteBytes(span, successiveReceivedPosition); // 4 bytes
                span = span.Slice(sizeof(int));

                ushort numberOfPairs = 0;
                var numberOfPairsSpan = span;
                BitConverter.TryWriteBytes(numberOfPairsSpan, numberOfPairs);
                span = span.Slice(sizeof(ushort)); // 2 bytes

                int startGene = -1;
                int endGene = -1;
                while (ackGene.TryPeek(out var geneSerial))
                {
                    if (startGene == -1)
                    {// Initial gene
                        startGene = geneSerial;
                        endGene = geneSerial + 1;
                    }
                    else if (endGene == geneSerial)
                    {// Serial genes
                        endGene = geneSerial + 1;
                    }
                    else
                    {// Not serial gene
                        // Console.WriteLine($"{startGene} - {endGene}");
                        BitConverter.TryWriteBytes(span, startGene);
                        span = span.Slice(sizeof(int));
                        BitConverter.TryWriteBytes(span, endGene);
                        span = span.Slice(sizeof(int));
                        numberOfPairs++;

                        if (span.Length < AckFrame.Margin)
                        {// Send the packet when the remaining length falls below the margin.
                            BitConverter.TryWriteBytes(numberOfPairsSpan, numberOfPairs);
                            goto NewPacket;
                        }

                        startGene = geneSerial;
                        endGene = geneSerial + 1;
                    }

                    ackGene.Dequeue();
                }

                if (startGene != -1)
                {
                    // Console.WriteLine($"{startGene} - {endGene}");
                    BitConverter.TryWriteBytes(span, startGene);
                    span = span.Slice(sizeof(int));
                    BitConverter.TryWriteBytes(span, endGene);
                    span = span.Slice(sizeof(int));
                    numberOfPairs++;
                    BitConverter.TryWriteBytes(numberOfPairsSpan, numberOfPairs);
                }

                if (span.Length >= AckFrame.Margin + (sizeof(int) * 2))
                {// Repeat the ranges received out of order while this packet has room, since an earlier acknowledgement may have been lost. They are ascending and come last.
                    var repeated = item.ReceiveTransmission.WriteReceivedRanges(span.Slice(0, span.Length - AckFrame.Margin));
                    if (repeated > 0)
                    {
                        span = span.Slice(repeated * sizeof(int) * 2);
                        numberOfPairs += (ushort)repeated;
                        BitConverter.TryWriteBytes(numberOfPairsSpan, numberOfPairs);
                    }
                }

                this.freeAckGene.Enqueue(ackGene);
            }
        }

        if (rentArray is not null)
        {// Send the packet if not empty.
            Send(maxLength - span.Length);
        }

        // ackQueue will be returned later for reuse.

        void Send(int spanLength)
        {
            if (NetConstants.LogLowLevelNet)
            {
                this.logger.GetWriter(LogLevel.Debug)?.Write($"{connection.ConnectionIdText} to {connection.DestinationEndpoint.ToString()}, SendAck");
            }

            connection.CreateAckPacket(rentArray, spanLength, out var packetLength);
            if (connection.MinimumNumberOfRelays == 0)
            {// No relay
                netSender.Send_NotThreadSafe(connection.DestinationEndpoint.EndPoint, rentArray.AsMemory(0, packetLength));
            }
            else
            {// Relay
                if (connection.CorrespondingRelayKey.TryEncrypt(connection.MinimumNumberOfRelays, new NetAddress(connection.DestinationEndpoint), rentArray.AsMemory(0, packetLength).Span, out var encrypted, out var relayEndpoint))
                {
                    netSender.Send_NotThreadSafe(relayEndpoint.EndPoint, encrypted);
                }

                rentArray.Return();
            }

            // rentMemory = rentMemory.Return(); // Moved
            rentArray = default;
        }
    }
}
