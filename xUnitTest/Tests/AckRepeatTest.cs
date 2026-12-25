// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using Arc.Collections;
using Arc.Unit;
using Microsoft.Extensions.DependencyInjection;
using Netsphere;
using Netsphere.Core;
using Netsphere.Packet;
using Xunit;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// The repetition of an Ack frame: a frame that reports genes of a block or a stream is sent once more after the delay, because it may be the only report of those genes.
/// So is a frame that acknowledges several bursts, because a single lost packet would look like the loss of all of them. A single burst and a discard notice are not repeated, and the queues of the frames are reused.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class AckRepeatTest
{
    private const uint BlockId = 7;
    private const uint BurstId = 9;
    private const uint DiscardedId = 1;
    private const int BlockGenes = 32; // The receive window of a block is its number of genes.
    private const ulong UnusedDataId = 0x41636B5265706561; // No responder has this id: the server receives the block and does not respond.

    private readonly NetFixture fixture;

    public AckRepeatTest(NetFixture fixture) => this.fixture = fixture;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnAcknowledgementOfABlockOrAStreamIsSentOnceMore(bool stream)
    {
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal);
        var sender = this.CreateSender();
        try
        {
            using var receiver = new ReceiveTransmission(connection, BlockId, null, null);
            var window = BlockGenes;
            if (stream)
            {// A stream of 100 bytes has a window of two genes: the data and the end.
                receiver.SetState_ReceivingStream(100);
                window = 2;
            }
            else
            {
                receiver.SetState_Receiving(BlockGenes);
            }

            var mics = Mics.FastSystem;
            Receive(receiver, 0);
            Assert.True(connection.AckRepeat);
            AssertDelay(connection, mics);
            AssertWaiting(terminal, connection, sender);

            // The delay has passed. If this frame is lost and no further gene arrives, the sender learns nothing until its timeout.
            mics = Mics.FastSystem;
            var first = Assert.Single(Assert.Single(Flush(terminal, connection, sender)).Acks);
            Assert.Equal((window, BlockId, 1), (first.MaxReceivePosition, first.TransmissionId, first.Successive));
            Assert.Equal([new Range(0, 1)], first.Ranges);

            // So the transmission waits once more, without a gene, for another delay: the genes that arrive until then join the repetition.
            Assert.False(connection.AckRepeat);
            Assert.NotNull(connection.AckQueue);
            var waiting = Assert.Single(connection.AckQueue);
            Assert.Same(receiver, waiting.ReceiveTransmission);
            Assert.Same(receiver.AckGene, waiting.AckGene);
            Assert.Empty(waiting.AckGene);
            AssertDelay(connection, mics);
            AssertWaiting(terminal, connection, sender);

            // The second frame reports the same cumulative position and the same window. It names no gene, because none has arrived since.
            var second = Assert.Single(Assert.Single(Flush(terminal, connection, sender)).Acks);
            Assert.Equal((window, BlockId, 1), (second.MaxReceivePosition, second.TransmissionId, second.Successive));
            Assert.Empty(second.Ranges);

            // The repetition is not repeated: nothing waits, and nothing is sent.
            Assert.Null(connection.AckQueue);
            Assert.Equal(0, connection.AckMics);
            Assert.Empty(Flush(terminal, connection, sender));
        }
        finally
        {
            sender.Stop();
        }
    }

    [Fact]
    public void TheRepetitionReportsTheGenesAboveAGap()
    {
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal);
        var sender = this.CreateSender();
        try
        {
            using var receiver = new ReceiveTransmission(connection, BlockId, null, null);
            receiver.SetState_Receiving(BlockGenes);
            Receive(receiver, 0);
            Receive(receiver, 2); // Gene 1 is missing.
            Receive(receiver, 3);

            // This frame does not arrive.
            var lost = Assert.Single(Assert.Single(Flush(terminal, connection, sender)).Acks);
            Assert.Equal(1, lost.Successive);
            Assert.Equal([0, 2, 3], lost.Genes.Distinct().Order());

            // The repetition has no gene of its own. The cumulative position stands for gene 0, and the range that was received out of order is written again.
            var ack = Assert.Single(Assert.Single(Flush(terminal, connection, sender)).Acks);
            Assert.Equal((BlockGenes, BlockId, 1), (ack.MaxReceivePosition, ack.TransmissionId, ack.Successive));
            Assert.Equal([new Range(2, 4)], ack.Ranges);
            Assert.Empty(Flush(terminal, connection, sender));
        }
        finally
        {
            sender.Stop();
        }
    }

    [Theory]
    [InlineData(1, 2)] // The next gene moves the cumulative position.
    [InlineData(0, 1)] // The same gene again: the sender has not received its acknowledgement, or the network has delivered it twice.
    public void AGeneBeforeTheRepetitionIsReportedByItAndRepeatedToo(int position, int successive)
    {
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal);
        var sender = this.CreateSender();
        try
        {
            using var receiver = new ReceiveTransmission(connection, BlockId, null, null);
            receiver.SetState_Receiving(BlockGenes);
            Receive(receiver, 0);
            var first = Assert.Single(Assert.Single(Flush(terminal, connection, sender)).Acks);
            Assert.Equal(1, first.Successive);
            Assert.Equal([new Range(0, 1)], first.Ranges);

            // A gene arrives while the repetition waits. It joins the entry of its transmission, and the frame needs a repetition of its own.
            Receive(receiver, position);
            Assert.True(connection.AckRepeat);
            Assert.NotNull(connection.AckQueue);
            Assert.Single(connection.AckQueue);
            var second = Assert.Single(Assert.Single(Flush(terminal, connection, sender)).Acks);
            Assert.Equal((BlockGenes, BlockId, successive), (second.MaxReceivePosition, second.TransmissionId, second.Successive));
            Assert.Equal([new Range(position, position + 1)], second.Ranges);

            // The third frame repeats the state without a gene, and it is the last one.
            var third = Assert.Single(Assert.Single(Flush(terminal, connection, sender)).Acks);
            Assert.Equal((BlockGenes, BlockId, successive), (third.MaxReceivePosition, third.TransmissionId, third.Successive));
            Assert.Empty(third.Ranges);
            Assert.Null(connection.AckQueue);
            Assert.Empty(Flush(terminal, connection, sender));
        }
        finally
        {
            sender.Stop();
        }
    }

    [Fact]
    public void ACompletedBurstIsAcknowledgedOnce()
    {
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal, 16); // With 10 transmissions or more, the acknowledgement of a burst waits in the queue.
        var sender = this.CreateSender();
        try
        {
            using var receiver = new ReceiveTransmission(connection, BurstId, null, null);
            receiver.SetState_Receiving(NetHelper.BurstGenes);
            for (var i = 0; i < NetHelper.BurstGenes; i++)
            {// An incomplete burst acknowledges nothing.
                Assert.Null(connection.AckQueue);
                Receive(receiver, i);
            }

            Assert.False(connection.AckRepeat);
            var ack = Assert.Single(Assert.Single(Flush(terminal, connection, sender)).Acks);
            Assert.True(ack.IsBurst);
            Assert.Equal(BurstId, ack.TransmissionId);

            // The sender of a burst sends all of it again after its timeout, and the burst is acknowledged again then. Another frame costs as much, so nothing waits for a repetition.
            Assert.Empty(Flush(terminal, connection, sender));
            Assert.Null(connection.AckQueue);

            // The genes of the burst arrive again: the frame was lost. They share one acknowledgement, and once again there is no repetition.
            Receive(receiver, 0);
            Receive(receiver, 1);
            Assert.False(connection.AckRepeat);
            ack = Assert.Single(Assert.Single(Flush(terminal, connection, sender)).Acks);
            Assert.True(ack.IsBurst);
            Assert.Equal(BurstId, ack.TransmissionId);
            Assert.Empty(Flush(terminal, connection, sender));
            Assert.Null(connection.AckQueue);
        }
        finally
        {
            sender.Stop();
        }
    }

    [Fact]
    public void AFrameWithSeveralBurstsIsSentOnceMore()
    {
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal, 16);
        var sender = this.CreateSender();
        try
        {
            using var burst = CompleteBurst(connection, BurstId);
            using var burst2 = CompleteBurst(connection, BurstId + 1);
            var mics = Mics.FastSystem;
            var first = Assert.Single(Flush(terminal, connection, sender));
            Assert.Equal([(AckFrame.Burst, BurstId), (AckFrame.Burst, BurstId + 1)], first.Acks.Select(x => (x.MaxReceivePosition, x.TransmissionId)));
            AssertDelay(connection, mics);
            AssertWaiting(terminal, connection, sender);

            // The queue that stands for a repeated burst belongs to all connections, so it must stay empty.
            terminal.AckQueue.AckBlock(connection, burst, 0);
            Assert.NotNull(burst.AckGene);
            Assert.Empty(burst.AckGene);

            // The repetition is marked, so that the sender does not take it for the acknowledgement of another datagram.
            var second = Assert.Single(Flush(terminal, connection, sender));
            Assert.Equal([(AckFrame.RepeatedBurst, BurstId), (AckFrame.RepeatedBurst, BurstId + 1)], second.Acks.Select(x => (x.MaxReceivePosition, x.TransmissionId)));

            // It is not repeated.
            Assert.Null(connection.AckQueue);
            Assert.Equal(0, connection.AckMics);
            Assert.Null(burst.AckGene);
            Assert.Null(burst2.AckGene);
            Assert.Empty(Flush(terminal, connection, sender));

            // Both queues are in the pool: the one of the frame, and the one that was taken for the repetition.
            var freeAckQueue = GetField<Queue<Queue<AckBuffer.ReceiveTransmissionAndAckGene>>>(terminal.AckQueue, "freeAckQueue");
            Assert.Equal(2, freeAckQueue.Count);
            Assert.All(freeAckQueue, x => Assert.Empty(x));
            Assert.Empty(GetField<ConcurrentQueue<Queue<int>>>(terminal.AckQueue, "freeAckGene")); // A burst needs no queue of genes.
        }
        finally
        {
            sender.Stop();
        }
    }

    [Fact]
    public void ABurstLeavesTheFramesAfterItsRepetition()
    {// Under a steady flow of requests, a burst joins the repetition of the frame before, and no additional frame is sent.
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal, 16);
        var sender = this.CreateSender();
        var bursts = new List<ReceiveTransmission>();
        try
        {
            bursts.Add(CompleteBurst(connection, 100));
            bursts.Add(CompleteBurst(connection, 101));
            Assert.Equal([100u, 101u], Assert.Single(Flush(terminal, connection, sender)).Acks.Select(x => x.TransmissionId));
            for (var i = 2u; i < 10; i++)
            {
                bursts.Add(CompleteBurst(connection, 100 + i));
                (int, uint)[] expected = i == 2
                    ? [(AckFrame.RepeatedBurst, 100), (AckFrame.RepeatedBurst, 101), (AckFrame.Burst, 102)]
                    : [(AckFrame.RepeatedBurst, 100 + i - 1), (AckFrame.Burst, 100 + i)];
                Assert.Equal(expected, Assert.Single(Flush(terminal, connection, sender)).Acks.Select(x => (x.MaxReceivePosition, x.TransmissionId)));
            }

            Assert.Equal([(AckFrame.RepeatedBurst, 109u)], Assert.Single(Flush(terminal, connection, sender)).Acks.Select(x => (x.MaxReceivePosition, x.TransmissionId)));
            Assert.Null(connection.AckQueue);
            Assert.All(bursts, x => Assert.Null(x.AckGene));

            // The next burst has a frame of its own again, which is not repeated.
            bursts.Add(CompleteBurst(connection, 110));
            Assert.Equal([(AckFrame.Burst, 110u)], Assert.Single(Flush(terminal, connection, sender)).Acks.Select(x => (x.MaxReceivePosition, x.TransmissionId)));
            Assert.Empty(Flush(terminal, connection, sender));
        }
        finally
        {
            bursts.ForEach(x => x.Dispose());
            sender.Stop();
        }
    }

    [Fact]
    public void ABurstThatArrivesAgainBeforeItsRepetitionIsAcknowledgedAgain()
    {// The sender has sent it again although it had arrived. Only the acknowledgement of the second datagram shows this.
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal, 16);
        var sender = this.CreateSender();
        try
        {
            using var burst = CompleteBurst(connection, BurstId);
            using var burst2 = CompleteBurst(connection, BurstId + 1);
            Assert.Single(Flush(terminal, connection, sender));

            Receive(burst, 0);
            Receive(burst, 1); // The genes of a burst share an acknowledgement.
            Assert.Equal(
                [(AckFrame.RepeatedBurst, BurstId), (AckFrame.RepeatedBurst, BurstId + 1), (AckFrame.Burst, BurstId)],
                Assert.Single(Flush(terminal, connection, sender)).Acks.Select(x => (x.MaxReceivePosition, x.TransmissionId)));
            Assert.Equal(
                [(AckFrame.RepeatedBurst, BurstId)],
                Assert.Single(Flush(terminal, connection, sender)).Acks.Select(x => (x.MaxReceivePosition, x.TransmissionId)));
            Assert.Null(burst.AckGene);
            Assert.Empty(Flush(terminal, connection, sender));
        }
        finally
        {
            sender.Stop();
        }
    }

    [Fact]
    public void AnInstantAcknowledgementOfABurstIsSentOnce()
    {// With less than 10 transmissions, the frame of a completed burst does not wait in the queue: it is sent through the packet terminal.
        var terminal = this.CreateTerminal();
        var packets = new PacketTerminal(this.fixture.NetUnit.NetBase, this.fixture.NetUnit.NetTerminal, this.fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>().RootLogService.GetLogger<PacketTerminal>());
        using var connection = this.CreateConnection(terminal, packetTerminal: packets);
        var sender = this.CreateSender();
        try
        {
            using var receiver = new ReceiveTransmission(connection, BurstId, null, null);
            receiver.SetState_Receiving(NetHelper.BurstGenes);
            for (var i = 0; i < NetHelper.BurstGenes; i++)
            {
                packets.ProcessSend(sender);
                Assert.Empty(TakeDatagrams(sender));
                Receive(receiver, i);
            }

            packets.ProcessSend(sender);
            var ack = Assert.Single(ReadAcks(connection, Assert.Single(TakeDatagrams(sender))));
            Assert.True(ack.IsBurst);
            Assert.Equal(BurstId, ack.TransmissionId);

            // Nothing waits for a repetition.
            Assert.False(connection.AckRepeat);
            Assert.Null(connection.AckQueue);
            Assert.Empty(Flush(terminal, connection, sender));
            packets.ProcessSend(sender);
            Assert.Empty(TakeDatagrams(sender));
        }
        finally
        {
            sender.Stop();
            packets.Stop();
        }
    }

    [Fact]
    public void ANoticeInTheRepetitionDoesNotProlongIt()
    {
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal, 16);
        var sender = this.CreateSender();
        try
        {
            using var block = new ReceiveTransmission(connection, BlockId, null, null);
            block.SetState_Receiving(BlockGenes);
            Receive(block, 0);
            Assert.Equal([BlockId], Assert.Single(Flush(terminal, connection, sender)).Acks.Select(x => x.TransmissionId));

            // A burst is completed and a gene of a discarded transmission arrives while the repetition of the block waits. Both join its frame.
            using var burst = new ReceiveTransmission(connection, BurstId, null, null);
            burst.SetState_Receiving(NetHelper.BurstGenes);
            for (var i = 0; i < NetHelper.BurstGenes; i++)
            {
                Receive(burst, i);
            }

            var discarded = connection.TryCreateReceiveTransmission(DiscardedId, null);
            Assert.NotNull(discarded);
            discarded.Dispose();
            Receive(discarded, 1);
            Assert.False(connection.AckRepeat);

            var second = Assert.Single(Flush(terminal, connection, sender));
            Assert.Equal([BlockId, BurstId, DiscardedId], second.Acks.Select(x => x.TransmissionId));
            Assert.Equal((BlockGenes, 1), (second.Acks[0].MaxReceivePosition, second.Acks[0].Successive));
            Assert.True(second.Acks[1].IsBurst);
            Assert.Equal((0, 0), (second.Acks[2].MaxReceivePosition, second.Acks[2].Successive));

            // No gene of the block has arrived since the first frame. The third one repeats the burst alone.
            Assert.Null(block.AckGene);
            Assert.Null(discarded.AckGene);
            Assert.Equal([(AckFrame.RepeatedBurst, BurstId)], Assert.Single(Flush(terminal, connection, sender)).Acks.Select(x => (x.MaxReceivePosition, x.TransmissionId)));
            Assert.Null(connection.AckQueue);
            Assert.Null(burst.AckGene);
            Assert.Empty(Flush(terminal, connection, sender));
        }
        finally
        {
            sender.Stop();
        }
    }

    [Fact]
    public void ABurstIsRepeatedAsABurstWithTheBlockOfItsFrame()
    {
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal, 16);
        var sender = this.CreateSender();
        try
        {
            using var burst = new ReceiveTransmission(connection, BurstId, null, null);
            burst.SetState_Receiving(NetHelper.BurstGenes);
            for (var i = 0; i < NetHelper.BurstGenes; i++)
            {
                Receive(burst, i);
            }

            using var block = new ReceiveTransmission(connection, BlockId, null, null);
            block.SetState_Receiving(BlockGenes);
            Receive(block, 0);

            // One frame acknowledges both.
            var first = Assert.Single(Flush(terminal, connection, sender));
            Assert.Equal(2, first.Acks.Count);
            Assert.True(first.Acks[0].IsBurst);
            Assert.Equal(BurstId, first.Acks[0].TransmissionId);
            Assert.Equal((BlockGenes, BlockId, 1), (first.Acks[1].MaxReceivePosition, first.Acks[1].TransmissionId, first.Acks[1].Successive));

            // The entry of the burst must not have the format of a block, (0, id, 0, no range), in the repetition:
            // a sender that has not received the first frame reads this as the notice of a discarded transmission, and reports a delivered burst as canceled.
            var second = Assert.Single(Flush(terminal, connection, sender));
            Assert.Equal(2, second.Acks.Count);
            Assert.Equal((AckFrame.RepeatedBurst, BurstId), (second.Acks[0].MaxReceivePosition, second.Acks[0].TransmissionId));
            var ack = second.Acks[1];
            Assert.Equal((BlockGenes, BlockId, 1), (ack.MaxReceivePosition, ack.TransmissionId, ack.Successive));
            Assert.Empty(ack.Ranges);
            Assert.Empty(Flush(terminal, connection, sender));
        }
        finally
        {
            sender.Stop();
        }
    }

    [Fact]
    public async Task TheRepetitionCompletesTheSenderOfABlockThatHasBeenReceived()
    {
        var terminal = this.CreateTerminal();
        using var client = this.CreateConnection(terminal);
        using var server = new ServerConnection(client);
        var sender = this.CreateSender();
        try
        {
            // The client sends a block of five genes, and the server receives all of them.
            var total = 5;
            var transmission = client.TryCreateSendTransmission();
            Assert.NotNull(transmission);
            var completion = new TaskCompletionSource<NetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var length = FirstGeneFrame.MaxGeneLength + ((total - 2) * FollowingGeneFrame.MaxGeneLength) + 1;
            var block = BytePool.Default.Rent(length).AsMemory(0, length);
            try
            {
                Assert.Equal(NetResult.Success, transmission.SendBlock(0, UnusedDataId, block, completion));
            }
            finally
            {
                block.Return();
            }

            Assert.Equal(total, transmission.GeneSerialMax);
            while (transmission.ProcessSingleSend(sender) == ProcessSendResult.Remaining)
            {
            }

            var genes = TakeDatagrams(sender);
            Assert.Equal(total, genes.Count);
            foreach (var x in genes)
            {
                Deliver(server, x);
            }

            // The receive transmission has ended and has no window anymore: the frame reports the position 0, and every gene. It does not arrive.
            var lost = Assert.Single(Assert.Single(Flush(terminal, server, sender)).Acks);
            Assert.Equal((0, transmission.TransmissionId, total), (lost.MaxReceivePosition, lost.TransmissionId, lost.Successive));
            Assert.Equal([new Range(0, total)], lost.Ranges);
            Assert.False(completion.Task.IsCompleted);

            // The repetition names no gene, and its cumulative position still tells that every gene was received.
            var repetition = Assert.Single(Flush(terminal, server, sender));
            var ack = Assert.Single(repetition.Acks);
            Assert.Equal((0, transmission.TransmissionId, total), (ack.MaxReceivePosition, ack.TransmissionId, ack.Successive));
            Assert.Empty(ack.Ranges);
            Assert.Empty(Flush(terminal, server, sender));

            // The sender completes with it. Without it, the sender would send the five genes again after its timeout.
            Deliver(client, repetition.Datagram);
            Assert.Equal(NetResult.Success, await completion.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.True(transmission.IsDisposed);
            Assert.Equal(0, client.SendTransmissionsCount);
            Assert.Equal(0, client.GetCongestionControl().NumberInFlight);
            Assert.Equal(0, client.ResendCount);
        }
        finally
        {
            sender.Stop();
            client.CloseAllTransmission();
            server.CloseAllTransmission();
        }
    }

    [Fact]
    public void ManyFramesReuseTheQueues()
    {
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal);
        var sender = this.CreateSender();
        var length = 12 + FirstGeneFrame.MaxGeneLength;
        var packet = BytePool.Default.Rent(length).AsMemory(0, length);
        try
        {
            using var receiver = new ReceiveTransmission(connection, BlockId, null, null);
            receiver.SetState_Receiving(BlockGenes);
            var prepare = typeof(NetSender).GetMethod("Prepare", BindingFlags.Instance | BindingFlags.NonPublic)!.CreateDelegate<Action>(sender);
            var datagrams = GetField<Queue<NetSender.Item>>(sender, "itemsIpv4");
            var freeAckQueue = GetField<Queue<Queue<AckBuffer.ReceiveTransmissionAndAckGene>>>(terminal.AckQueue, "freeAckQueue");
            var freeAckGene = GetField<ConcurrentQueue<Queue<int>>>(terminal.AckQueue, "freeAckGene");

            // A frame and its repetition exist at the same time, each with a queue of entries and a queue of genes. The first round creates them.
            Assert.Equal(2 * 16, SendFrames(16));
            Assert.Equal(2, freeAckQueue.Count);
            Assert.Equal(2, freeAckGene.Count);

            // The same four queues serve every further frame. An empty queue takes 40 bytes: a single new one in every round would be 80,000 bytes.
            // The limit leaves room for packets that the shared pool has to create while other threads hold its packets.
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var sent = SendFrames(2_000);
            allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
            Assert.Equal(2 * 2_000, sent);
            Assert.Equal(2, freeAckQueue.Count);
            Assert.Equal(2, freeAckGene.Count);
            Assert.True(allocated < 60_000, $"4,000 frames allocated {allocated} bytes.");

            int SendFrames(int rounds)
            {// In each round the gene arrives again, its frame is sent, and then the repetition of the frame. Returns the number of datagrams.
                var count = 0;
                for (var i = 0; i < rounds; i++)
                {
                    receiver.ProcessReceive_Gene(DataControl.Valid, 0, packet);
                    prepare();
                    connection.AckMics = 0;
                    terminal.AckQueue.ProcessSend(sender);
                    connection.AckMics = 0;
                    terminal.AckQueue.ProcessSend(sender);
                    while (datagrams.TryDequeue(out var datagram))
                    {
                        datagram.MemoryOwner.Return();
                        count++;
                    }
                }

                return count;
            }
        }
        finally
        {
            packet.Return();
            sender.Stop();
        }
    }

    [Fact]
    public void ADiscardNoticeIsSentOnce()
    {
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal);
        var sender = this.CreateSender();
        try
        {
            // The request timed out or was canceled, and a gene of its response arrives.
            var receiver = connection.TryCreateReceiveTransmission(DiscardedId, null);
            Assert.NotNull(receiver);
            receiver.Dispose();
            Receive(receiver, 1);
            Assert.False(connection.AckRepeat);
            var notice = Assert.Single(Assert.Single(Flush(terminal, connection, sender)).Acks);
            Assert.Equal((0, receiver.TransmissionId, 0), (notice.MaxReceivePosition, notice.TransmissionId, notice.Successive));
            Assert.Empty(notice.Ranges);

            // A sender that has not received the notice sends a gene again, which is answered by another notice. So the notice itself is not repeated.
            Assert.Empty(Flush(terminal, connection, sender));
            Assert.Null(connection.AckQueue);
        }
        finally
        {
            sender.Stop();
        }
    }

    [Fact]
    public void ATransmissionLeavesTheFrameAfterItsRepetition()
    {
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal);
        var sender = this.CreateSender();
        var receivers = new List<ReceiveTransmission>();
        try
        {
            for (var i = 0; i < 20; i++)
            {// One block after the other receives a gene, each of them before the repetition of the frame before is sent.
                var receiver = new ReceiveTransmission(connection, (uint)(100 + i), null, null);
                receivers.Add(receiver);
                receiver.SetState_Receiving(BlockGenes);
                Receive(receiver, 0);

                // The frame repeats the state of the block before, and reports the gene of this block. The earlier blocks have been reported twice.
                // Otherwise the frame after n blocks has n entries of 14 bytes each, every 10 milliseconds.
                uint[] expected = i == 0 ? [100] : [(uint)(100 + i - 1), (uint)(100 + i)];
                var frame = Assert.Single(Flush(terminal, connection, sender));
                Assert.Equal(expected, frame.Acks.Select(x => x.TransmissionId));
            }
        }
        finally
        {
            foreach (var x in receivers)
            {
                x.Dispose();
            }

            sender.Stop();
        }
    }

    [Fact]
    public void ManyTransmissionsInARowReuseTheQueues()
    {
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal);
        var sender = this.CreateSender();
        var receivers = new List<ReceiveTransmission>();
        try
        {
            var freeAckQueue = GetField<Queue<Queue<AckBuffer.ReceiveTransmissionAndAckGene>>>(terminal.AckQueue, "freeAckQueue");
            var freeAckGene = GetField<ConcurrentQueue<Queue<int>>>(terminal.AckQueue, "freeAckGene");
            for (var i = 0; i < 200; i++)
            {// The gene of a new block joins the repetition of the frame before.
                var receiver = new ReceiveTransmission(connection, (uint)(100 + i), null, null);
                receivers.Add(receiver);
                receiver.SetState_Receiving(BlockGenes);
                Receive(receiver, 0);
                Assert.Single(Flush(terminal, connection, sender));

                // Only the block that has just been reported waits. The blocks before it hold no queue anymore.
                Assert.NotNull(connection.AckQueue);
                Assert.Same(receiver, Assert.Single(connection.AckQueue).ReceiveTransmission);
                Assert.All(receivers.SkipLast(1), x => Assert.Null(x.AckGene));
            }

            // The last repetition ends the exchange, and every queue is in its pool again.
            var last = Assert.Single(Assert.Single(Flush(terminal, connection, sender)).Acks);
            Assert.Equal(receivers[^1].TransmissionId, last.TransmissionId);
            Assert.Null(connection.AckQueue);
            Assert.Null(receivers[^1].AckGene);
            Assert.Empty(Flush(terminal, connection, sender));

            // Two queues of entries: a frame and its repetition. Three queues of genes: the two entries of a frame, and the one entry of its repetition.
            // If the entries stayed in the frames, there would be a queue of genes for every block.
            Assert.Equal(2, freeAckQueue.Count);
            Assert.Equal(3, freeAckGene.Count);
        }
        finally
        {
            foreach (var x in receivers)
            {
                x.Dispose();
            }

            sender.Stop();
        }
    }

    [Fact]
    public void ADiscardNoticeIsNotRepeatedWithTheGeneOfAnotherTransmission()
    {
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal);
        var sender = this.CreateSender();
        try
        {
            var discarded = connection.TryCreateReceiveTransmission(DiscardedId, null);
            Assert.NotNull(discarded);
            discarded.Dispose();
            Receive(discarded, 1);

            using var block = new ReceiveTransmission(connection, BlockId, null, null);
            block.SetState_Receiving(BlockGenes);
            Receive(block, 0);

            // The notice and the gene share a frame.
            var first = Assert.Single(Flush(terminal, connection, sender));
            Assert.Equal([discarded.TransmissionId, BlockId], first.Acks.Select(x => x.TransmissionId));

            // The frame is repeated for the block only.
            var second = Assert.Single(Flush(terminal, connection, sender));
            Assert.Equal([BlockId], second.Acks.Select(x => x.TransmissionId));
            Assert.Empty(Flush(terminal, connection, sender));
        }
        finally
        {
            sender.Stop();
        }
    }

    private static ReceiveTransmission CompleteBurst(Connection connection, uint transmissionId)
    {
        var receiver = new ReceiveTransmission(connection, transmissionId, null, null);
        receiver.SetState_Receiving(NetHelper.BurstGenes);
        for (var i = 0; i < NetHelper.BurstGenes; i++)
        {
            Receive(receiver, i);
        }

        return receiver;
    }

    private static void Receive(ReceiveTransmission receiver, int position)
    {// A gene of the full length arrives.
        var length = position == 0 ? 12 + FirstGeneFrame.MaxGeneLength : FollowingGeneFrame.MaxGeneLength;
        var packet = BytePool.Default.Rent(length).AsMemory(0, length);
        try
        {
            receiver.ProcessReceive_Gene(DataControl.Valid, position, packet);
        }
        finally
        {
            packet.Return();
        }
    }

    private static void AssertDelay(Connection connection, long startMics)
    {// The frame of the connection waits for the delay, counted from the cached clock at a moment after startMics.
        // The cached clock is never ahead of the real one. Half of the delay allows for a reading that two sender threads have stored in the wrong order.
        Assert.InRange(connection.AckMics, startMics + (NetConstants.AckDelayMics / 2), Mics.GetSystem() + NetConstants.AckDelayMics);
    }

    private static void AssertWaiting(ConnectionTerminal terminal, Connection connection, NetSender sender)
    {// The delay of the connection has not passed: its Ack frame is not sent yet.
        // The clock cannot be stopped, so the end of the delay is moved far away instead. Flush() moves it into the past.
        connection.AckMics = long.MaxValue;
        PrepareSender(sender, 1);
        terminal.AckQueue.ProcessSend(sender);
        Assert.Empty(TakeDatagrams(sender));
        Assert.NotNull(connection.AckQueue);
    }

    private static List<Frame> Flush(ConnectionTerminal terminal, Connection connection, NetSender sender)
    {// The delay of the connection has passed: sends its Ack frame, and reads it as the peer does.
        // The sender takes a single datagram in this round. Otherwise a test thread that is suspended within ProcessSend() for longer than the delay would send the repetition in the same round.
        connection.AckMics = 0;
        PrepareSender(sender, 1);
        terminal.AckQueue.ProcessSend(sender);
        var frames = new List<Frame>();
        foreach (var x in TakeDatagrams(sender))
        {
            frames.Add(new(x, ReadAcks(connection, x)));
        }

        return frames;
    }

    private static List<byte[]> TakeDatagrams(NetSender sender)
    {// The datagrams that the sender would have sent in this round.
        var packets = GetField<Queue<NetSender.Item>>(sender, "itemsIpv4");
        var datagrams = new List<byte[]>();
        while (packets.TryDequeue(out var packet))
        {
            datagrams.Add(packet.MemoryOwner.Span.ToArray());
            packet.MemoryOwner.Return();
        }

        return datagrams;
    }

    private static List<Ack> ReadAcks(Connection connection, byte[] datagram)
    {// Decryption is in place, so it takes a copy.
        var span = ((byte[])datagram.Clone()).AsSpan();
        var packetType = (PacketType)BitConverter.ToUInt16(span.Slice(8));
        Assert.True(packetType == PacketType.Protected || packetType == PacketType.ProtectedResponse);
        var salt = BitConverter.ToUInt32(span.Slice(4));
        var nonce = BitConverter.ToUInt64(span.Slice(PacketHeader.Length));
        span = span.Slice(PacketHeader.Length + ProtectedPacket.Length);
        Assert.True(connection.TryDecrypt(salt, nonce, span, span.Length, out var written));
        Assert.Equal(FrameType.Ack, (FrameType)BitConverter.ToUInt16(span));

        span = span.Slice(2, written - 2);
        var acks = new List<Ack>();
        while (!span.IsEmpty)
        {
            var maxReceivePosition = BitConverter.ToInt32(span);
            var transmissionId = BitConverter.ToUInt32(span.Slice(4));
            span = span.Slice(8);
            if (maxReceivePosition < 0)
            {// A burst has neither a position nor ranges.
                acks.Add(new(maxReceivePosition, transmissionId, 0, []));
                continue;
            }

            var ack = new Ack(maxReceivePosition, transmissionId, BitConverter.ToInt32(span), []);
            var pairCount = BitConverter.ToUInt16(span.Slice(4));
            span = span.Slice(6);
            for (var i = 0; i < pairCount; i++)
            {
                ack.Ranges.Add(new(BitConverter.ToInt32(span), BitConverter.ToInt32(span.Slice(4))));
                span = span.Slice(8);
            }

            acks.Add(ack);
        }

        return acks;
    }

    private static void Deliver(Connection connection, byte[] datagram)
    {// The connection decrypts in place and shares the memory with its genes, so it receives a rented copy.
        var copy = PacketPool.Rent().AsMemory(0, datagram.Length);
        datagram.CopyTo(copy.Span);
        connection.ProcessReceive(copy);
        copy.Return();
    }

    private static T GetField<T>(object instance, string name)
        => (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

    private static void PrepareSender(NetSender sender, int capacity)
    {// A new round of the sender, in which it takes this number of datagrams.
        typeof(NetSender).GetMethod("Prepare", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sender, null);
        typeof(NetSender).GetProperty(nameof(NetSender.SendCapacity))!.SetValue(sender, capacity);
    }

    private ConnectionTerminal CreateTerminal()
        => new(this.fixture.NetUnit.ServiceProvider, this.fixture.NetUnit.NetTerminal); // No thread sends the acknowledgements and genes of this terminal.

    private ClientConnection CreateConnection(ConnectionTerminal terminal, uint maxTransmissions = 4, PacketTerminal? packetTerminal = null)
    {
        var connection = new ClientConnection(packetTerminal ?? this.fixture.NetUnit.NetTerminal.PacketTerminal, terminal, 12345, Alternative.NetNode, new(0, new IPEndPoint(IPAddress.Loopback, 12345)));
        connection.Initialize(new ConnectionAgreement() { MaxTransmissions = maxTransmissions, MaxStreamLength = 1_000_000, }, new byte[Connection.EmbryoSize]);
        return connection;
    }

    private NetSender CreateSender()
    {// A sender that only queues the datagrams.
        var sender = new NetSender(this.fixture.NetUnit.NetTerminal, this.fixture.NetUnit.NetBase, this.fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>().RootLogService.GetLogger<NetSender>());
        PrepareSender(sender, NetConstants.SendCapacityPerRound);
        return sender;
    }

    private sealed record Frame(byte[] Datagram, List<Ack> Acks);

    private sealed record Ack(int MaxReceivePosition, uint TransmissionId, int Successive, List<Range> Ranges)
    {
        public bool IsBurst
            => this.MaxReceivePosition < 0;

        public IEnumerable<int> Genes
            => this.Ranges.SelectMany(x => Enumerable.Range(x.Start.Value, x.End.Value - x.Start.Value));
    }
}
