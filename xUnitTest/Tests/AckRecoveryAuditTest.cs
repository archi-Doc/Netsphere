// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using Arc.Collections;
using Arc.Unit;
using Microsoft.Extensions.DependencyInjection;
using Netsphere;
using Netsphere.Core;
using Netsphere.Packet;
using Netsphere.Responder;
using Xunit;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// Acknowledgements and loss detection: a lost acknowledgement, a gene that is lost twice, and a receiver that has given up.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class AckRecoveryAuditTest
{
    private const ulong SlowBlockId = 0x41636B5265636F76;
    private const ulong PausingStreamId = 0x41636B5265636F77;

    private readonly NetFixture fixture;

    public AckRecoveryAuditTest(NetFixture fixture) => this.fixture = fixture;

    [Fact]
    public void ALostAcknowledgementIsRepeatedByTheNextOne()
    {
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal);
        var sender = this.CreateSender();
        try
        {
            using var receiver = new ReceiveTransmission(connection, 7, null, null);
            receiver.SetState_Receiving(32);
            Receive(receiver, 0);
            for (var i = 2; i < 10; i++)
            {// Gene 1 is missing.
                Receive(receiver, i);
            }

            // This acknowledgement does not arrive.
            var lost = Assert.Single(this.Flush(terminal, connection, sender));
            Assert.Equal(1, lost.Successive);
            Assert.Equal([0, 2, 3, 4, 5, 6, 7, 8, 9], lost.Genes.Distinct().Order());

            Receive(receiver, 10);
            var ack = Assert.Single(this.Flush(terminal, connection, sender));
            Assert.Equal(1, ack.Successive);
            Assert.Equal(Enumerable.Range(2, 9), ack.Genes.Distinct().Order());
            Assert.Equal(new Range(2, 11), ack.Ranges[^1]); // The highest range comes last: an earlier version of the sender takes the last one.

            // The sender takes only the missing gene for lost.
            var control = new CubicCongestionControl(connection);
            connection.CongestionControl = control;
            using var transmission = this.SendBlock(connection, sender, 32);
            transmission.ProcessReceive_AckBlock(ack.MaxReceivePosition, ack.Successive, ToBytes(ack.Ranges), (ushort)ack.Ranges.Count);
            Assert.Equal([1], GetField<Queue<SendGene>>(control, "genesLossDetected").Select(x => x.GeneSerial));
            Assert.Equal(22, control.NumberInFlight);
        }
        finally
        {
            sender.Stop();
        }
    }

    [Fact]
    public void AnAcknowledgementInOrderIsNotRepeated()
    {
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal);
        var sender = this.CreateSender();
        try
        {
            using var receiver = new ReceiveTransmission(connection, 7, null, null);
            receiver.SetState_Receiving(32);
            for (var i = 0; i < 10; i++)
            {
                Receive(receiver, i);
            }

            var ack = Assert.Single(this.Flush(terminal, connection, sender));
            Assert.Equal(10, ack.Successive);
            Assert.Equal([new Range(0, 10)], ack.Ranges);

            // A gene above a gap is reported together with the gap that is still open, but a filled gap is not reported again.
            Receive(receiver, 12);
            ack = Assert.Single(this.Flush(terminal, connection, sender));
            Assert.Equal(10, ack.Successive);
            Assert.All(ack.Ranges, x => Assert.Equal(new Range(12, 13), x));
            Receive(receiver, 10);
            Receive(receiver, 11);
            ack = Assert.Single(this.Flush(terminal, connection, sender));
            Assert.Equal(13, ack.Successive);
            Assert.Equal([new Range(10, 12)], ack.Ranges);
        }
        finally
        {
            sender.Stop();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheHighestRangeDecidesWhichGenesAreLost(bool ascending)
    {
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal);
        var sender = this.CreateSender();
        try
        {
            var control = new CubicCongestionControl(connection);
            connection.CongestionControl = control;
            using var transmission = this.SendBlock(connection, sender, 20);

            // A resent gene arrives between new ones, so the ranges are not sorted.
            List<Range> ranges = ascending ? [new(4, 5), new(10, 14)] : [new(10, 14), new(4, 5)];
            transmission.ProcessReceive_AckBlock(transmission.GeneSerialMax, 0, ToBytes(ranges), 2);
            int[] expected = [0, 1, 2, 3, 5, 6, 7, 8, 9];
            Assert.Equal(expected, GetField<Queue<SendGene>>(control, "genesLossDetected").Select(x => x.GeneSerial).Order());
            var genes = GetField<SendGene.GoshujinClass>(transmission, "genes").GeneSerialListChain;
            Assert.All(expected, x => Assert.Equal(SendGene.State.LossDetected, genes.GetOrDefault(x)!.CurrentState));
            Assert.All(Enumerable.Range(14, 6), x => Assert.Equal(SendGene.State.Sent, genes.GetOrDefault(x)!.CurrentState));
        }
        finally
        {
            sender.Stop();
        }
    }

    [Fact]
    public void AResentGeneIsLostAgainOnlyIfALaterGeneWasAcknowledged()
    {
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal);
        connection.AddRtt(200_000); // Nothing times out during the test.
        var sender = this.CreateSender();
        try
        {
            var control = new CubicCongestionControl(connection);
            connection.CongestionControl = control;
            using var transmission = this.SendBlock(connection, sender, 20);
            var genes = GetField<SendGene.GoshujinClass>(transmission, "genes").GeneSerialListChain;
            var lossQueue = GetField<Queue<SendGene>>(control, "genesLossDetected");
            var lost = Enumerable.Range(0, 5).Select(x => genes.GetOrDefault(x)!).ToArray();
            foreach (var x in lost)
            {// Sent a second ago.
                SetSentMics(x, x.SentMics - 1_000_000);
            }

            transmission.ProcessReceive_AckBlock(transmission.GeneSerialMax, 0, ToBytes([new(5, 10)]), 1);
            Assert.Equal(lost, lossQueue);
            for (var i = 0; i < 10 && lossQueue.Count > 0; i++)
            {
                PrepareSender(sender);
                ((ICongestionControl)control).Process(sender, 1_000, 1d);
            }

            Assert.All(lost, x => Assert.Equal(SendGene.State.Resent, x.CurrentState));
            Assert.Equal(5, connection.ResendCount);
            var resentMics = lost.Max(x => x.SentMics);

            // The next acknowledgement repeats the range and adds genes that were sent before the retransmission.
            // It does not show that the retransmission was lost.
            transmission.ProcessReceive_AckBlock(transmission.GeneSerialMax, 0, ToBytes([new(5, 10), new(10, 15)]), 2);
            Assert.Empty(lossQueue);
            Assert.All(lost, x => Assert.Equal(SendGene.State.Resent, x.CurrentState));
            Assert.Equal(10, control.NumberInFlight);

            // A gene that was sent after the retransmission has arrived, but the resent genes have not.
            SetSentMics(genes.GetOrDefault(15)!, resentMics + 100_000);
            transmission.ProcessReceive_AckBlock(transmission.GeneSerialMax, 0, ToBytes([new(15, 16)]), 1);
            Assert.Equal(lost, lossQueue);
            Assert.All(lost, x => Assert.Equal(SendGene.State.LossDetected, x.CurrentState));
        }
        finally
        {
            sender.Stop();
        }
    }

    [Fact]
    public void TheTimeoutCoversTheLongestWaitOfAnAcknowledgement()
    {
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal);
        connection.AddRtt(30_000);
        var sender = this.CreateSender();
        try
        {
            connection.CongestionControl = new CubicCongestionControl(connection);
            using var transmission = this.SendBlock(connection, sender, 64);
            var genes = GetField<SendGene.GoshujinClass>(transmission, "genes").GeneSerialListChain;
            var now = Mics.FastSystem;
            for (var i = 0; i < 64; i++)
            {// The receiver collects acknowledgements for 10 milliseconds: the first gene has waited 60 milliseconds, the last one 50.
                SetSentMics(genes.GetOrDefault(i)!, now - 60_000 + (i * 156));
            }

            transmission.ProcessReceive_AckBlock(transmission.GeneSerialMax, transmission.GeneSerialMax, Span<byte>.Empty, 0);
            var late = (int)(Mics.GetSystem() - now); // A pause of the test lengthens every wait.
            Assert.True(transmission.IsDisposed);

            // The estimate follows the latest genes of the frame, and the timeout still covers the first one.
            Assert.InRange(connection.SmoothedRtt, 45_000, 58_000 + late);
            Assert.True(connection.RetransmissionTimeout >= 60_000 + (connection.SmoothedRtt >> 2) + 10_000 - 8, $"{connection.RetransmissionTimeout} {connection.SmoothedRtt} {connection.RttVar}");
        }
        finally
        {
            sender.Stop();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ADiscardedBlockTellsTheSender(bool received)
    {
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal);
        var sender = this.CreateSender();
        try
        {
            var receiver = connection.TryCreateReceiveTransmission(1, null);
            Assert.NotNull(receiver);
            if (received)
            {
                receiver.SetState_Receiving(10);
                Receive(receiver, 0);
                Assert.Single(this.Flush(terminal, connection, sender));
            }

            // The request timed out or was canceled.
            receiver.Dispose();
            Receive(receiver, 1);
            var ack = Assert.Single(this.Flush(terminal, connection, sender));
            Assert.Equal((0, 1u, received ? 1 : 0), (ack.MaxReceivePosition, ack.TransmissionId, ack.Successive));
            Assert.Empty(ack.Ranges);

            // A sender that does not understand it is not told forever.
            for (var i = 0; i < 20; i++)
            {
                Receive(receiver, 2);
            }

            Assert.Single(this.Flush(terminal, connection, sender));
            for (var i = 0; i < 20; i++)
            {
                Receive(receiver, 2);
                this.Flush(terminal, connection, sender);
            }

            Receive(receiver, 2);
            Assert.Empty(this.Flush(terminal, connection, sender));
        }
        finally
        {
            sender.Stop();
        }
    }

    [Fact]
    public void ALostDiscardNoticeIsRepeated()
    {
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal);
        var sender = this.CreateSender();
        try
        {
            var receiver = connection.TryCreateReceiveTransmission(1, null);
            Assert.NotNull(receiver);
            receiver.Dispose();
            for (var i = 0; i < 20; i++)
            {// The whole window arrives before the notice is sent.
                Receive(receiver, i);
            }

            Assert.Single(this.Flush(terminal, connection, sender)); // Lost
            Receive(receiver, 0);
            var ack = Assert.Single(this.Flush(terminal, connection, sender));
            Assert.Equal((0, 1u, 0), (ack.MaxReceivePosition, ack.TransmissionId, ack.Successive));
            Assert.Empty(ack.Ranges);
        }
        finally
        {
            sender.Stop();
        }
    }

    [Theory]
    [InlineData(0, 1)] // A small response
    [InlineData(0, 20)]
    [InlineData(1, -1)] // A stream
    public void ALateResponseIsRefused(ushort transmissionMode, int totalGenes)
    {// The server has needed so long for the response that the record of the request has been released.
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal);
        var sender = this.CreateSender();
        try
        {
            var requests = new uint[3];
            for (var i = 0; i < requests.Length; i++)
            {
                using var request = connection.TryCreateSendTransmission();
                requests[i] = request!.TransmissionId;
            }

            var receivers = GetReceivers(connection);
            for (var i = 0; i < requests.Length; i++)
            {
                if (i != 1)
                {// The first gene of the second response is lost.
                    ReceiveFirstGene(requests[i]);
                    Assert.Equal(i + 1, receivers.Count);
                }

                for (var j = 1; j < 10; j++)
                {
                    ReceiveFollowingGene(requests[i], j);
                }

                // The genes share a notice.
                var ack = Assert.Single(this.Flush(terminal, connection, sender));
                Assert.Equal((0, requests[i], 0), (ack.MaxReceivePosition, ack.TransmissionId, ack.Successive));
                Assert.Empty(ack.Ranges);
                Assert.Equal(i + 1, receivers.Count);
            }

            // A server that does not understand it is not told forever.
            for (var i = 0; i < 20; i++)
            {
                ReceiveFirstGene(requests[0]);
                this.Flush(terminal, connection, sender);
            }

            ReceiveFirstGene(requests[0]);
            Assert.Empty(this.Flush(terminal, connection, sender));
            Assert.Equal(requests.Length, receivers.Count);
            Assert.Equal(0, connection.ReceiveTransmissionsCount);

            // The client has not created these requests.
            foreach (var x in new uint[] { 0, requests[^1] + TransmissionSequence.Step, requests[0] + 1, })
            {
                ReceiveFirstGene(x);
                ReceiveFollowingGene(x, 1);
            }

            Assert.Empty(this.Flush(terminal, connection, sender));
            Assert.Equal(requests.Length, receivers.Count);

            // The records are released like the others.
            ReleaseRecords(connection);
        }
        finally
        {
            sender.Stop();
        }

        void ReceiveFirstGene(uint transmissionId)
        {
            var length = FirstGeneFrame.LengthExcludingFrameType + FirstGeneFrame.MaxGeneLength;
            var packet = BytePool.Default.Rent(length).AsMemory(0, totalGenes == 1 ? length - 1 : length);
            packet.Span.Clear();
            BitConverter.TryWriteBytes(packet.Span, transmissionMode);
            BitConverter.TryWriteBytes(packet.Span.Slice(2), transmissionId);
            BitConverter.TryWriteBytes(packet.Span.Slice(6), (ushort)DataControl.Valid);
            BitConverter.TryWriteBytes(packet.Span.Slice(12), totalGenes);
            connection.ProcessReceive_FirstGene(packet);
            packet.Return();
        }

        void ReceiveFollowingGene(uint transmissionId, int position)
        {
            var length = FollowingGeneFrame.LengthExcludingFrameType + FollowingGeneFrame.MaxGeneLength;
            var packet = BytePool.Default.Rent(length).AsMemory(0, length);
            packet.Span.Clear();
            BitConverter.TryWriteBytes(packet.Span, transmissionId);
            BitConverter.TryWriteBytes(packet.Span.Slice(4), (ushort)DataControl.Valid);
            BitConverter.TryWriteBytes(packet.Span.Slice(6), position);
            connection.ProcessReceive_FollowingGene(packet);
            packet.Return();
        }
    }

    [Fact]
    public async Task ADiscardedStreamIsReleasedAfterItsEndWasQueued()
    {
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal);
        var sender = this.CreateSender();
        try
        {
            var transmission = connection.TryCreateSendTransmission();
            Assert.NotNull(transmission);
            Assert.Equal(NetResult.Success, transmission.SendStream(5_000));
            var sent = transmission.SentTcs!.Task;
            var stream = new SendStream(transmission, 5_000, 0);
            Assert.Equal(NetResult.Success, await stream.Send(new byte[5_000], TestContext.Current.CancellationToken));
            Assert.Equal(NetTransmissionMode.StreamCompleted, transmission.Mode); // The whole length is queued.
            while (transmission.ProcessSingleSend(sender) == ProcessSendResult.Remaining)
            {
            }

            Assert.Equal(transmission.GeneSerialMax, connection.GetCongestionControl().NumberInFlight);

            // A receiver that has ended normally still acknowledges each gene.
            transmission.ProcessReceive_AckBlock(0, 0, ToBytes([new(1, 2)]), 1);
            Assert.False(transmission.IsDisposed);

            // The receiver was discarded before the first gene arrived.
            transmission.ProcessReceive_AckBlock(0, 0, Span<byte>.Empty, 0);
            Assert.True(transmission.IsDisposed);
            Assert.Equal(NetResult.Canceled, await sent.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Equal(0, connection.GetCongestionControl().NumberInFlight);
            Assert.Equal(0, connection.SendTransmissionsCount);
        }
        finally
        {
            sender.Stop();
        }
    }

    [Fact]
    public async Task ADiscardedStreamDoesNotKeepTheWindowFull()
    {// The writer pauses, so it does not notice for a long time that the receiver has discarded the stream.
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal);
        var sender = this.CreateSender();
        try
        {
            var transmission = connection.TryCreateSendTransmission();
            Assert.NotNull(transmission);
            Assert.Equal(NetResult.Success, transmission.SendStream(50_000));
            var stream = new SendStream(transmission, 50_000, 0);
            Assert.Equal(NetResult.Success, await stream.Send(new byte[5_000], TestContext.Current.CancellationToken));
            while (transmission.ProcessSingleSend(sender) == ProcessSendResult.Remaining)
            {
            }

            Assert.Equal(transmission.GeneSerialMax, connection.GetCongestionControl().NumberInFlight);
            Assert.Equal(NetResult.Success, await stream.Send(new byte[5_000], TestContext.Current.CancellationToken)); // This part has not been sent yet.

            transmission.ProcessReceive_AckBlock(0, 0, Span<byte>.Empty, 0);
            Assert.Equal(0, connection.GetCongestionControl().NumberInFlight);
            Assert.Equal(ProcessSendResult.Complete, transmission.ProcessSingleSend(sender));
            Assert.Equal(0, connection.GetCongestionControl().NumberInFlight);

            // The writer learns it with its next operation.
            Assert.Equal(NetTransmissionMode.Stream, transmission.Mode);
            Assert.Equal(NetResult.Canceled, await stream.Send(new byte[1], TestContext.Current.CancellationToken));
            Assert.Equal(0, connection.SendTransmissionsCount);
        }
        finally
        {
            sender.Stop();
        }
    }

    [Fact]
    public async Task ADiscardedTransmissionIsReleased()
    {
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal);
        var sender = this.CreateSender();
        try
        {
            // The receiver has received three genes and gave up.
            var (block, completion) = Send(13_000);
            Assert.Equal(NetTransmissionMode.Block, block.Mode);
            block.ProcessReceive_AckBlock(block.GeneSerialMax, 3, Span<byte>.Empty, 0);
            Assert.False(block.IsDisposed);
            block.ProcessReceive_AckBlock(0, 3, Span<byte>.Empty, 0);
            Assert.True(block.IsDisposed);
            Assert.Equal(NetResult.Canceled, await completion.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Equal(0, connection.SendTransmissionsCount);
            Assert.Equal(0, connection.GetCongestionControl().NumberInFlight);

            // A receiver that has received everything reports the same position.
            (block, completion) = Send(13_000);
            block.ProcessReceive_AckBlock(0, block.GeneSerialMax, Span<byte>.Empty, 0);
            Assert.Equal(NetResult.Success, await completion.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

            // A small block: the receiver was discarded before the first gene arrived.
            var (burst, burstCompletion) = Send(100);
            Assert.Equal(NetTransmissionMode.Burst, burst.Mode);
            burst.ProcessReceive_AckBlock(0, 0, Span<byte>.Empty, 0);
            Assert.True(burst.IsDisposed);
            Assert.Equal(NetResult.Canceled, await burstCompletion.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

            // An earlier version of the receiver acknowledges a small block with a range.
            (burst, burstCompletion) = Send(100);
            burst.ProcessReceive_AckBlock(0, 0, ToBytes([new(0, 1)]), 1);
            Assert.Equal(NetResult.Success, await burstCompletion.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Equal(0, connection.SendTransmissionsCount);
        }
        finally
        {
            sender.Stop();
        }

        (SendTransmission Transmission, TaskCompletionSource<NetResult> Completion) Send(int length)
        {
            var transmission = connection.TryCreateSendTransmission();
            Assert.NotNull(transmission);
            var completion = new TaskCompletionSource<NetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var memory = BytePool.Default.Rent(length).AsMemory(0, length);
            try
            {
                Assert.Equal(NetResult.Success, transmission.SendBlock(0, 0, memory, completion));
            }
            finally
            {
                memory.Return();
            }

            while (transmission.ProcessSingleSend(sender) == ProcessSendResult.Remaining)
            {
            }

            return (transmission, completion);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADiscardedStreamCancelsTheWriter(bool pending)
    {
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal);
        using var transmission = new SendTransmission(connection, 42);
        Assert.Equal(NetResult.Success, transmission.SendStream(100));
        var stream = new SendStream(transmission, 100, 0);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        Assert.Equal(NetResult.Success, await stream.Send(new byte[] { 1 }, timeout.Token));
        if (pending)
        {// The window of two genes is full, and the writer waits.
            Assert.Equal(NetResult.Success, await stream.Send(new byte[] { 2 }, timeout.Token));
            var send = stream.Send(new byte[] { 3 }, timeout.Token);
            await Task.Delay(50, timeout.Token);
            Assert.False(send.IsCompleted);
            transmission.ProcessReceive_AckBlock(0, 0, Span<byte>.Empty, 0);
            Assert.Equal(NetResult.Canceled, await send);
            Assert.Equal(2, stream.SentLength);
        }
        else
        {
            transmission.ProcessReceive_AckBlock(0, 1, Span<byte>.Empty, 0);
            Assert.Equal(NetResult.Canceled, await stream.Send(new byte[] { 2 }, timeout.Token));
            Assert.Equal(1, stream.SentLength);
        }

        for (var i = 0; i < 100 && !transmission.IsDisposed; i++)
        {
            await Task.Delay(10, timeout.Token);
        }

        Assert.True(transmission.IsDisposed);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(int.MaxValue)]
    public void AStreamGeneBeyondTheWindowIsNeitherStoredNorAcknowledged(int position)
    {
        var terminal = this.CreateTerminal();
        using var connection = this.CreateConnection(terminal);
        var receiver = new ReceiveTransmission(connection, 7, null, null);
        receiver.SetState_ReceivingStream(100);
        Assert.Equal(2, receiver.MaxReceivePosition);
        var packet = BytePool.Default.Rent(16).AsMemory(0, 16);
        try
        {
            receiver.ProcessReceive_Gene(DataControl.Valid, position, packet);
            Assert.Equal(1, packet.Owner!.ReferenceCount);
            Assert.Equal(0, receiver.SuccessiveReceivedPosition);
            Assert.Null(connection.AckQueue);
            Assert.Equal(2, receiver.MaxReceivePosition);

            // A gene within the window is stored and acknowledged.
            receiver.ProcessReceive_Gene(DataControl.Valid, 1, packet);
            Assert.Equal(2, packet.Owner!.ReferenceCount);
            Assert.NotNull(connection.AckQueue);
        }
        finally
        {
            receiver.Dispose();
            packet.Return();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // The server needs so long that the client has released the record of the request.
    public async Task AnAbandonedResponseDoesNotBlockTheConnection(bool released)
    {
        this.fixture.NetUnit.Responders.Register(SlowBlockResponder.Instance);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var connection = await this.fixture.NetUnit.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);

        // The response is large, and the client stops waiting for it before it starts.
        using (var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token))
        {
            cancellation.CancelAfter(100);
            var response = await connection.SendAndReceive<int, byte[]>(500_000, SlowBlockId, cancellation.Token);
            Assert.Equal(NetResult.Canceled, response.Result);
        }

        if (released)
        {
            ReleaseRecords(connection);
        }

        // The server sends the response for nobody. Its genes must not keep the window of the connection full.
        await Task.Delay(SlowBlockResponder.DelayMilliseconds + 300, timeout.Token);
        Assert.Equal(2, await connection.GetService<IBasicService>().IncrementInt(1).WaitAsync(TimeSpan.FromSeconds(5), timeout.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // The server needs so long that the client has released the record of the request.
    public async Task AnAbandonedStreamDoesNotBlockTheConnection(bool released)
    {
        var responder = PausingStreamResponder.Instance;
        this.fixture.NetUnit.Responders.Register(responder);
        responder.Written = new(TaskCreationOptions.RunContinuationsAsynchronously);
        responder.Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        responder.Canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var connection = await this.fixture.NetUnit.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);

        // The client stops waiting before the stream starts.
        using (var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token))
        {
            cancellation.CancelAfter(100);
            var (result, stream) = await connection.SendAndReceiveStream(0, PausingStreamId, cancellation.Token);
            Assert.Equal(NetResult.Canceled, result);
            Assert.Null(stream);
        }

        if (released)
        {
            ReleaseRecords(connection);
        }

        // The server has written the first part for nobody, and waits for the next one. Its genes must not keep the window of the connection full meanwhile.
        Assert.Equal(NetResult.Success, await responder.Written.Task.WaitAsync(timeout.Token));
        for (var i = 0; i < 5; i++)
        {
            await Task.Delay(50, timeout.Token);
            Assert.Equal(2, await connection.GetService<IBasicService>().IncrementInt(1).WaitAsync(TimeSpan.FromSeconds(5), timeout.Token));
        }

        responder.Resume.SetResult();
        Assert.Equal(NetResult.Canceled, await responder.Canceled.Task.WaitAsync(timeout.Token));
    }

    private static void Receive(ReceiveTransmission receiver, int position)
    {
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

    private static byte[] ToBytes(List<Range> ranges)
        => MemoryMarshal.AsBytes<int>(ranges.SelectMany(x => new[] { x.Start.Value, x.End.Value }).ToArray()).ToArray();

    private static ReceiveTransmission.GoshujinClass GetReceivers(Connection connection)
        => (ReceiveTransmission.GoshujinClass)typeof(Connection).GetField("receiveTransmissions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connection)!;

    private static void ReleaseRecords(Connection connection)
    {// The time for which the records of ended transmissions are kept passes.
        var receivers = GetReceivers(connection);
        using (receivers.LockObject.EnterScope())
        {
            Assert.NotEmpty(receivers);
            foreach (var x in receivers)
            {
                Assert.True(x.IsDisposed);
                x.ReceivedOrDisposedMics -= NetConstants.TransmissionDisposalMics;
            }

            connection.CleanReceiveTransmission();
            Assert.Empty(receivers);
        }
    }

    private static void SetSentMics(SendGene gene, long mics)
        => typeof(SendGene).GetField("<SentMics>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(gene, mics);

    private static T GetField<T>(object instance, string name)
        => (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

    private static void PrepareSender(NetSender sender)
        => typeof(NetSender).GetMethod("Prepare", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sender, null);

    private ConnectionTerminal CreateTerminal()
        => new(this.fixture.NetUnit.ServiceProvider, this.fixture.NetUnit.NetTerminal); // No thread sends the acknowledgements and genes of this terminal.

    private ClientConnection CreateConnection(ConnectionTerminal terminal)
    {
        var connection = new ClientConnection(this.fixture.NetUnit.NetTerminal.PacketTerminal, terminal, 12345, Alternative.NetNode, new(0, new IPEndPoint(IPAddress.Loopback, 12345)));
        connection.Initialize(new ConnectionAgreement() { MaxStreamLength = 1_000_000, }, new byte[Connection.EmbryoSize]);
        return connection;
    }

    private NetSender CreateSender()
    {
        var sender = new NetSender(this.fixture.NetUnit.NetTerminal, this.fixture.NetUnit.NetBase, this.fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>().RootLogService.GetLogger<NetSender>());
        PrepareSender(sender);
        return sender;
    }

    private SendTransmission SendBlock(ClientConnection connection, NetSender sender, int genes)
    {// A block of this number of genes, all of them sent once.
        var length = FirstGeneFrame.MaxGeneLength + ((genes - 2) * FollowingGeneFrame.MaxGeneLength) + 1;
        var transmission = new SendTransmission(connection, 42);
        var memory = BytePool.Default.Rent(length).AsMemory(0, length);
        try
        {
            Assert.Equal(NetResult.Success, transmission.SendBlock(0, 0, memory, null));
        }
        finally
        {
            memory.Return();
        }

        Assert.Equal(genes, transmission.GeneSerialMax);
        for (var i = 0; i < genes; i++)
        {
            transmission.ProcessSingleSend(sender);
        }

        Assert.Equal(genes, connection.GetCongestionControl().NumberInFlight);
        return transmission;
    }

    private List<Ack> Flush(ConnectionTerminal terminal, ClientConnection connection, NetSender sender)
    {// Sends the queued acknowledgements of the connection, and reads them as the peer does.
        // The sender takes a single datagram in this round. Otherwise a test thread that is suspended within ProcessSend() for longer than the delay would send the repetition in the same round.
        connection.AckMics = 0;
        PrepareSender(sender);
        typeof(NetSender).GetProperty(nameof(NetSender.SendCapacity))!.SetValue(sender, 1);
        terminal.AckQueue.ProcessSend(sender);
        var packets = GetField<Queue<NetSender.Item>>(sender, "itemsIpv4");
        var acks = new List<Ack>();
        while (packets.TryDequeue(out var packet))
        {
            try
            {
                var span = packet.MemoryOwner.Span;
                var packetType = (PacketType)BitConverter.ToUInt16(span.Slice(8));
                if (packetType != PacketType.Protected)
                {
                    continue;
                }

                var salt = BitConverter.ToUInt32(span.Slice(4));
                var nonce = BitConverter.ToUInt64(span.Slice(PacketHeader.Length));
                span = span.Slice(PacketHeader.Length + ProtectedPacket.Length);
                Assert.True(connection.TryDecrypt(salt, nonce, span, span.Length, out var written));
                if ((FrameType)BitConverter.ToUInt16(span) != FrameType.Ack)
                {
                    continue;
                }

                span = span.Slice(2, written - 2);
                while (!span.IsEmpty)
                {
                    var ack = new Ack(BitConverter.ToInt32(span), BitConverter.ToUInt32(span.Slice(4)), BitConverter.ToInt32(span.Slice(8)), []);
                    var pairCount = BitConverter.ToUInt16(span.Slice(12));
                    span = span.Slice(14);
                    for (var i = 0; i < pairCount; i++)
                    {
                        ack.Ranges.Add(new(BitConverter.ToInt32(span), BitConverter.ToInt32(span.Slice(4))));
                        span = span.Slice(8);
                    }

                    acks.Add(ack);
                }
            }
            finally
            {
                packet.MemoryOwner.Return();
            }
        }

        return acks;
    }

    private sealed record Ack(int MaxReceivePosition, uint TransmissionId, int Successive, List<Range> Ranges)
    {
        public IEnumerable<int> Genes
            => this.Ranges.SelectMany(x => Enumerable.Range(x.Start.Value, x.End.Value - x.Start.Value));
    }

    private sealed class SlowBlockResponder : INetResponder
    {// Answers with a block of the requested size after a while.
        public const int DelayMilliseconds = 300;

        public static readonly INetResponder Instance = new SlowBlockResponder();

        public ulong DataId => SlowBlockId;

        public void Respond(TransmissionContext transmissionContext)
        {
            var valid = Tinyhand.TinyhandSerializer.TryDeserialize<int>(transmissionContext.RentMemory.Memory.Span, out var size);
            transmissionContext.Return();
            if (!valid)
            {
                transmissionContext.SendResultAndForget(NetResult.DeserializationFailed);
                return;
            }

            _ = Task.Run(async () =>
            {
                await Task.Delay(DelayMilliseconds);
                transmissionContext.SendAndForget(new byte[size], SlowBlockId);
            });
        }
    }

    private sealed class PausingStreamResponder : INetResponder
    {// Answers with a stream after a while, and pauses after the first part of it.
        public static readonly PausingStreamResponder Instance = new();

        public TaskCompletionSource<NetResult> Written { get; set; } = new(); // The result of the first part.

        public TaskCompletionSource Resume { get; set; } = new();

        public TaskCompletionSource<NetResult> Canceled { get; set; } = new(); // The first result after the pause that is not a success.

        public ulong DataId => PausingStreamId;

        public void Respond(TransmissionContext transmissionContext)
        {
            transmissionContext.Return();
            _ = Task.Run(async () =>
            {
                await Task.Delay(300);
                var (result, stream) = transmissionContext.GetSendStream(300_000);
                if (stream is null)
                {
                    this.Written.TrySetResult(result);
                    return;
                }

                this.Written.TrySetResult(await stream.Send(new byte[100_000]));
                await this.Resume.Task;
                while ((result = await stream.Send(new byte[1])) == NetResult.Success)
                {// The notice of the client has not arrived yet.
                    await Task.Delay(20);
                }

                this.Canceled.TrySetResult(result);
            });
        }
    }
}
