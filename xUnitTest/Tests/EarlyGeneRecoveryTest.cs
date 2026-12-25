// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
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
/// Recovery without a retransmission: genes that the network delivers before the first gene of their transmission wait for it.<br/>
/// A stream writer whose knocks are lost knocks again soon, a response stream whose reader gave up is discarded, and the response tells why a request stream was discarded.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class EarlyGeneRecoveryTest
{
    private const ulong RequestId = 0x4561726C7947656E; // The id of BlockRecorder. No other responder uses it.
    private const ulong ResponseId = 0x4561726C79526573;
    private const uint TransmissionId = 77;
    private const int MaxEarlyGenes = 32; // Connection.MaxEarlyGenes
    private const long EarlyGeneRetentionMics = 2_000_000; // Connection.EarlyGeneRetentionMics, 2 seconds.
    private const int StreamLength = 5_000;

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);

    private readonly NetFixture fixture;

    public EarlyGeneRecoveryTest(NetFixture fixture) => this.fixture = fixture;

    public enum Closing
    {
        Dispose,
        CloseAllTransmission,
    }

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    #region EarlyGene

    [Fact]
    public async Task ABlockWhoseFirstGeneArrivesLastIsCompletedWithoutARetransmission()
    {
        this.fixture.NetUnit.Responders.Register(BlockRecorder.Instance);
        using var link = new Link(this.fixture);
        const int Genes = 6;
        var data = CreateData(BlockLength(Genes));
        var (request, sent) = link.SendBlock(link.Client, data, RequestId);
        Assert.Equal(NetTransmissionMode.Block, request.Mode);
        var datagrams = link.TakeDatagrams();
        Assert.Equal(Genes, datagrams.Length);

        // The network delivers the first gene last. Only this gene tells the mode and the size, so the others wait for it:
        // the server creates no transmission and acknowledges nothing.
        var early = new List<BytePool.RentedMemory>();
        for (var i = 1; i < Genes; i++)
        {
            early.Add(link.Deliver(link.Server, datagrams[i]));
        }

        Assert.Equal(Genes - 1, GetEarlyGeneCount(link.Server));
        Assert.All(early, x => Assert.Equal(2, x.Owner!.ReferenceCount));
        Assert.Empty(GetReceivers(link.Server));
        Assert.Null(link.Server.AckQueue);
        Assert.Empty(BlockRecorder.Instance.Take(link.Server));

        // The first gene creates the transmission, and the genes that waited complete the block.
        link.Deliver(link.Server, datagrams[0]);
        var block = Assert.Single(BlockRecorder.Instance.Take(link.Server));
        Assert.Equal(request.TransmissionId, block.TransmissionId);
        Assert.True(data.AsSpan().SequenceEqual(block.Data));
        Assert.Equal(NetResult.Success, Assert.Single(GetReceivers(link.Server)).Result);
        Assert.Equal(0, GetEarlyGeneCount(link.Server));
        Assert.All(link.Delivered, x => Assert.Equal(1, x.Owner!.ReferenceCount)); // The block was copied: no frame is kept.

        // The acknowledgement covers every gene, so the sender is done although it has sent each gene only once.
        foreach (var x in link.SendAcks(link.Server))
        {
            link.Deliver(link.Client, x);
        }

        Assert.Equal(NetResult.Success, await sent.Task.WaitAsync(WaitLimit, TestToken));
        Assert.True(request.IsDisposed);
        Assert.Equal(Genes, link.Client.SendCount);
        Assert.Equal(0, link.Client.ResendCount);
    }

    [Fact]
    public async Task ABurstWhoseFirstGeneArrivesLastIsCompletedWithoutARetransmission()
    {
        this.fixture.NetUnit.Responders.Register(BlockRecorder.Instance);
        using var link = new Link(this.fixture);
        var data = CreateData(3_000);
        Assert.Equal(3, NetHelper.CalculateGene(data.Length).NumberOfGenes);
        var (request, sent) = link.SendBlock(link.Client, data, RequestId);
        Assert.Equal(NetTransmissionMode.Burst, request.Mode);
        var datagrams = link.TakeDatagrams();
        Assert.Equal(3, datagrams.Length);

        // Gene 1 and gene 2 overtake gene 0.
        BytePool.RentedMemory[] early = [link.Deliver(link.Server, datagrams[1]), link.Deliver(link.Server, datagrams[2])];
        Assert.Equal(2, GetEarlyGeneCount(link.Server));
        Assert.All(early, x => Assert.Equal(2, x.Owner!.ReferenceCount));
        Assert.Empty(GetReceivers(link.Server));
        Assert.Null(link.Server.AckQueue);
        Assert.Empty(PacketTerminalAccess.GetPackets(link.Packets)); // A burst is acknowledged by a frame of its own, which has not been sent.
        Assert.Empty(BlockRecorder.Instance.Take(link.Server));

        link.Deliver(link.Server, datagrams[0]);
        var block = Assert.Single(BlockRecorder.Instance.Take(link.Server));
        Assert.Equal(request.TransmissionId, block.TransmissionId);
        Assert.True(data.AsSpan().SequenceEqual(block.Data));
        Assert.Equal(NetResult.Success, Assert.Single(GetReceivers(link.Server)).Result);
        Assert.Equal(0, GetEarlyGeneCount(link.Server));
        Assert.All(link.Delivered, x => Assert.Equal(1, x.Owner!.ReferenceCount));

        // The complete burst is acknowledged at once, and the sender is done although it has sent each gene only once.
        var ack = Assert.Single(PacketTerminalAccess.GetPackets(link.Packets));
        Assert.Equal(FrameType.Ack, ReadFrameType(link.Server, ack.MemoryOwner));
        Assert.Null(link.Server.AckQueue);
        link.Deliver(link.Client, ack.MemoryOwner);
        Assert.Equal(NetResult.Success, await sent.Task.WaitAsync(WaitLimit, TestToken));
        Assert.True(request.IsDisposed);
        Assert.Equal(3, link.Client.SendCount);
        Assert.Equal(0, link.Client.ResendCount);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(6)]
    public async Task AResponseWhoseFirstGeneArrivesLastIsCompletedWithoutARetransmission(int genes)
    {// Three genes are a burst, six genes a block.
        using var link = new Link(this.fixture);
        var completion = new TaskCompletionSource<NetResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var receiver = link.Client.TryCreateReceiveTransmission(TransmissionId, completion);
        Assert.NotNull(receiver);
        var data = CreateData(BlockLength(genes));
        var (response, sent) = link.SendBlock(link.Server, data, ResponseId, TransmissionId);
        var datagrams = link.TakeDatagrams();
        Assert.Equal(genes, datagrams.Length);

        // The client waits for the response. Its receiver learns the mode and the size from the first gene, and keeps the genes that arrive before it.
        var early = new List<BytePool.RentedMemory>();
        for (var i = 1; i < genes; i++)
        {
            early.Add(link.Deliver(link.Client, datagrams[i]));
        }

        Assert.Equal(genes - 1, GetEarlyGeneCount(link.Client));
        Assert.All(early, x => Assert.Equal(2, x.Owner!.ReferenceCount));
        Assert.Equal(NetTransmissionMode.Initial, receiver.Mode);
        Assert.False(completion.Task.IsCompleted);
        Assert.Null(link.Client.AckQueue);
        Assert.Empty(PacketTerminalAccess.GetPackets(link.Packets));

        link.Deliver(link.Client, datagrams[0]);
        var received = await completion.Task.WaitAsync(WaitLimit, TestToken);
        try
        {
            Assert.Equal(NetResult.Success, received.Result);
            Assert.Equal(ResponseId, received.DataId);
            Assert.True(data.AsSpan().SequenceEqual(received.Received.Span));
        }
        finally
        {
            received.Return();
        }

        Assert.Equal(0, GetEarlyGeneCount(link.Client));
        Assert.All(link.Delivered, x => Assert.Equal(1, x.Owner!.ReferenceCount));

        // The server is done although it has sent each gene only once.
        link.DeliverAcks(link.Client, link.Server);
        Assert.Equal(NetResult.Success, await sent.Task.WaitAsync(WaitLimit, TestToken));
        Assert.True(response.IsDisposed);
        Assert.Equal(genes, link.Server.SendCount);
        Assert.Equal(0, link.Server.ResendCount);
    }

    [Fact]
    public async Task AResponseStreamWhoseFirstGeneArrivesLastIsReadWithoutARetransmission()
    {
        using var link = new Link(this.fixture);
        var started = new TaskCompletionSource<NetResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var receiver = link.Client.TryCreateReceiveTransmission(TransmissionId, started);
        Assert.NotNull(receiver);
        var data = CreateData(StreamLength);
        var (transmission, stream) = await QueueStream(link.Server, data);
        var genes = transmission.GeneSerialMax;
        Assert.True(genes > 2);
        while (transmission.ProcessSingleSend(link.Sender) == ProcessSendResult.Remaining)
        {
        }

        var datagrams = link.TakeDatagrams();
        Assert.Equal(genes, datagrams.Length);

        // The first gene announces the stream and its length. The genes that arrive before it wait, and the caller does not get the stream yet.
        for (var i = 1; i < genes; i++)
        {
            link.Deliver(link.Client, datagrams[i]);
        }

        Assert.Equal(genes - 1, GetEarlyGeneCount(link.Client));
        Assert.Equal(NetTransmissionMode.Initial, receiver.Mode);
        Assert.False(started.Task.IsCompleted);
        Assert.Null(link.Client.AckQueue);

        link.Deliver(link.Client, datagrams[0]);
        var response = await started.Task.WaitAsync(WaitLimit, TestToken);
        Assert.Equal(NetResult.Success, response.Result);
        Assert.Equal(ResponseId, response.DataId);
        Assert.Equal(StreamLength, response.Additional);
        Assert.Equal(NetTransmissionMode.Stream, receiver.Mode);
        Assert.Equal(0, GetEarlyGeneCount(link.Client));
        Assert.Equal(genes, receiver.SuccessiveReceivedPosition);

        // The whole stream is there: the reader gets it at once.
        var reader = new ReceiveStream(receiver, response.DataId, response.Additional);
        var buffer = new byte[StreamLength];
        Assert.Equal((NetResult.Completed, StreamLength), await reader.Receive(buffer, TestToken));
        Assert.True(data.AsSpan().SequenceEqual(buffer));
        Assert.All(link.Delivered, x => Assert.Equal(1, x.Owner!.ReferenceCount));

        // The reader has released its transmission, so the acknowledgement reports the window 0. It acknowledges every gene:
        // the server is done although it has sent each gene only once.
        var completion = stream.Complete(TestToken);
        Assert.False(completion.IsCompleted);
        link.DeliverAcks(link.Client, link.Server);
        Assert.Equal(NetResult.Success, await completion.WaitAsync(WaitLimit, TestToken));
        Assert.True(transmission.IsDisposed);
        Assert.Equal(genes, link.Server.SendCount);
        Assert.Equal(0, link.Server.ResendCount);
    }

    [Fact]
    public void EarlyGenesWaitForTheFirstGeneOfTheirOwnTransmission()
    {
        this.fixture.NetUnit.Responders.Register(BlockRecorder.Instance);
        using var link = new Link(this.fixture);
        const int Genes = 5;
        var data1 = CreateData(BlockLength(Genes), 1);
        var data2 = CreateData(BlockLength(Genes), 2);
        var (request1, _) = link.SendBlock(link.Client, data1, RequestId);
        var datagrams1 = link.TakeDatagrams();
        var (request2, _) = link.SendBlock(link.Client, data2, RequestId);
        var datagrams2 = link.TakeDatagrams();
        Assert.NotEqual(request1.TransmissionId, request2.TransmissionId);

        // The following genes of two requests arrive alternately, before both first genes.
        var early1 = new List<BytePool.RentedMemory>();
        var early2 = new List<BytePool.RentedMemory>();
        for (var i = 1; i < Genes; i++)
        {
            early1.Add(link.Deliver(link.Server, datagrams1[i]));
            early2.Add(link.Deliver(link.Server, datagrams2[i]));
        }

        Assert.Equal(2 * (Genes - 1), GetEarlyGeneCount(link.Server));

        // The first gene of the second request takes the genes of this request only.
        link.Deliver(link.Server, datagrams2[0]);
        var block = Assert.Single(BlockRecorder.Instance.Take(link.Server));
        Assert.Equal(request2.TransmissionId, block.TransmissionId);
        Assert.True(data2.AsSpan().SequenceEqual(block.Data));
        Assert.Equal(Genes - 1, GetEarlyGeneCount(link.Server));
        Assert.All(early1, x => Assert.Equal(2, x.Owner!.ReferenceCount));
        Assert.All(early2, x => Assert.Equal(1, x.Owner!.ReferenceCount));

        link.Deliver(link.Server, datagrams1[0]);
        block = Assert.Single(BlockRecorder.Instance.Take(link.Server));
        Assert.Equal(request1.TransmissionId, block.TransmissionId);
        Assert.True(data1.AsSpan().SequenceEqual(block.Data));
        Assert.Equal(0, GetEarlyGeneCount(link.Server));
        Assert.All(link.Delivered, x => Assert.Equal(1, x.Owner!.ReferenceCount));
    }

    [Fact]
    public void TheOldestEarlyGenesAreReplacedBeyondTheLimit()
    {
        this.fixture.NetUnit.Responders.Register(BlockRecorder.Instance);
        using var link = new Link(this.fixture);
        const int Replaced = 8;
        const int Genes = 1 + MaxEarlyGenes + Replaced; // Gene 0 and 40 following genes, 8 more than a connection keeps.
        var data = CreateData(BlockLength(Genes));
        link.SendBlock(link.Client, data, RequestId);
        var datagrams = link.TakeDatagrams();
        Assert.Equal(Genes, datagrams.Length);

        var early = new List<BytePool.RentedMemory>();
        for (var i = 1; i < Genes; i++)
        {
            early.Add(link.Deliver(link.Server, datagrams[i]));
        }

        // Gene 33 to 40 have taken the places of gene 1 to 8, whose frames were returned. Gene 9 to 40 wait.
        Assert.Equal(MaxEarlyGenes, GetEarlyGeneCount(link.Server));
        Assert.All(early.Take(Replaced), x => Assert.Equal(1, x.Owner!.ReferenceCount));
        Assert.All(early.Skip(Replaced), x => Assert.Equal(2, x.Owner!.ReferenceCount));
        Assert.Empty(GetReceivers(link.Server));
        Assert.Null(link.Server.AckQueue);

        // The first gene takes the 32 genes that wait: the receiver has gene 0 and gene 9 to 40.
        link.Deliver(link.Server, datagrams[0]);
        Assert.Equal(0, GetEarlyGeneCount(link.Server));
        Assert.Empty(BlockRecorder.Instance.Take(link.Server));
        var receiver = Assert.Single(GetReceivers(link.Server));
        Assert.Equal(1, receiver.SuccessiveReceivedPosition);
        Span<byte> ranges = stackalloc byte[4 * sizeof(int)];
        Assert.Equal(1, receiver.WriteReceivedRanges(ranges));
        Assert.Equal((Replaced + 1, Genes), (BitConverter.ToInt32(ranges), BitConverter.ToInt32(ranges.Slice(sizeof(int)))));

        // The replaced genes are missing like lost datagrams. The block is complete as soon as they arrive again.
        for (var i = 1; i <= Replaced; i++)
        {
            link.Deliver(link.Server, datagrams[i]);
        }

        var block = Assert.Single(BlockRecorder.Instance.Take(link.Server));
        Assert.True(data.AsSpan().SequenceEqual(block.Data));
        Assert.Equal(NetResult.Success, receiver.Result);
        Assert.All(link.Delivered, x => Assert.Equal(1, x.Owner!.ReferenceCount));
    }

    [Fact]
    public async Task AnEarlyGeneIsReleasedWhenItHasWaitedForTheRetentionTime()
    {
        using var link = new Link(this.fixture);
        var completion = new TaskCompletionSource<NetResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var receiver = link.Client.TryCreateReceiveTransmission(TransmissionId, completion);
        Assert.NotNull(receiver);
        const int Genes = 5;
        var data = CreateData(BlockLength(Genes));
        link.SendBlock(link.Server, data, ResponseId, TransmissionId);
        var datagrams = link.TakeDatagrams();
        var early = new List<BytePool.RentedMemory>();
        for (var i = 1; i < Genes; i++)
        {
            early.Add(link.Deliver(link.Client, datagrams[i]));
        }

        Assert.Equal(Genes - 1, GetEarlyGeneCount(link.Client));

        // Gene 1 has waited a microsecond longer than 2 seconds and gene 2 for 1 second. Gene 3 and gene 4 have just arrived.
        ElapseEarlyGene(link.Client, 1, EarlyGeneRetentionMics + 1);
        ElapseEarlyGene(link.Client, 2, EarlyGeneRetentionMics / 2);
        link.Client.CleanTransmission();
        Assert.Equal(Genes - 2, GetEarlyGeneCount(link.Client));
        Assert.Equal(1, early[0].Owner!.ReferenceCount);
        Assert.All(early.Skip(1), x => Assert.Equal(2, x.Owner!.ReferenceCount));
        Assert.Equal(NetTransmissionMode.Initial, receiver.Mode); // The receiver itself still waits for the response.
        Assert.Equal(1, link.Client.ReceiveTransmissionsCount);
        Assert.False(completion.Task.IsCompleted);

        // The genes that were kept still count. The released gene is missing like a lost datagram, and the response is complete when it arrives again.
        link.Deliver(link.Client, datagrams[0]);
        Assert.Equal(0, GetEarlyGeneCount(link.Client));
        Assert.Equal(1, receiver.SuccessiveReceivedPosition);
        Assert.False(completion.Task.IsCompleted);
        link.Deliver(link.Client, datagrams[1]);
        var received = await completion.Task.WaitAsync(WaitLimit, TestToken);
        try
        {
            Assert.Equal(NetResult.Success, received.Result);
            Assert.True(data.AsSpan().SequenceEqual(received.Received.Span));
        }
        finally
        {
            received.Return();
        }

        Assert.All(link.Delivered, x => Assert.Equal(1, x.Owner!.ReferenceCount));
    }

    [Theory]
    [InlineData(Closing.Dispose)]
    [InlineData(Closing.CloseAllTransmission)]
    public async Task ClosingAConnectionReleasesEveryEarlyGene(Closing closing)
    {
        using var link = new Link(this.fixture);
        var completion = new TaskCompletionSource<NetResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiver = link.Client.TryCreateReceiveTransmission(TransmissionId, completion);
        Assert.NotNull(receiver);
        const int Genes = 5;
        link.SendBlock(link.Server, CreateData(BlockLength(Genes)), ResponseId, TransmissionId);
        var datagrams = link.TakeDatagrams();
        var early = new List<BytePool.RentedMemory>();
        for (var i = 1; i < Genes; i++)
        {
            early.Add(link.Deliver(link.Client, datagrams[i]));
        }

        Assert.Equal(Genes - 1, GetEarlyGeneCount(link.Client));
        Assert.All(early, x => Assert.Equal(2, x.Owner!.ReferenceCount));

        if (closing == Closing.Dispose)
        {// The connection is closed. Its transmissions stay registered for a while, and its early genes do not.
            link.Client.Dispose();
        }
        else
        {// The closed connection is released.
            link.Client.CloseAllTransmission();
        }

        Assert.Equal(0, GetEarlyGeneCount(link.Client));
        Assert.All(early, x => Assert.Equal(1, x.Owner!.ReferenceCount));
        Assert.Equal(NetResult.Closed, (await completion.Task.WaitAsync(WaitLimit, TestToken)).Result);
    }

    [Fact]
    public void AClientKeepsNoGeneOfAnUnknownTransmission()
    {
        using var link = new Link(this.fixture);
        link.SendBlock(link.Server, CreateData(BlockLength(5)), ResponseId, TransmissionId);
        var datagrams = link.TakeDatagrams();

        // A client receives only the responses to its own requests, and it has not sent this one: no first gene will be accepted that the gene could wait for.
        var gene = link.Deliver(link.Client, datagrams[1]);
        Assert.Equal(0, GetEarlyGeneCount(link.Client));
        Assert.Equal(1, gene.Owner!.ReferenceCount);
        Assert.Empty(GetReceivers(link.Client));
        Assert.Null(link.Client.AckQueue);

        // The same gene is kept as soon as the client waits for this response.
        using var receiver = link.Client.TryCreateReceiveTransmission(TransmissionId, null);
        Assert.NotNull(receiver);
        gene = link.Deliver(link.Client, datagrams[1]);
        Assert.Equal(1, GetEarlyGeneCount(link.Client));
        Assert.Equal(2, gene.Owner!.ReferenceCount);
        Assert.Equal(NetTransmissionMode.Initial, receiver.Mode);
    }

    [Fact]
    public void TheCleanerReleasesTheArrayWhenNoEarlyGeneWaits()
    {
        this.fixture.NetUnit.Responders.Register(BlockRecorder.Instance);
        using var link = new Link(this.fixture);
        var data = CreateData(BlockLength(3));
        for (var i = 0; i < 2; i++)
        {// The second round shows that the array is created again.
            Assert.Null(GetField<Array?>(link.Server, "earlyGenes"));
            link.SendBlock(link.Client, data, RequestId);
            var datagrams = link.TakeDatagrams();
            link.Deliver(link.Server, datagrams[1]);
            link.Deliver(link.Server, datagrams[2]);

            // The array stays as long as a gene waits in it.
            var genes = GetField<Array?>(link.Server, "earlyGenes");
            Assert.NotNull(genes);
            link.Server.CleanTransmission();
            Assert.Same(genes, GetField<Array?>(link.Server, "earlyGenes"));
            Assert.Equal(2, GetEarlyGeneCount(link.Server));
            Assert.Equal(2, GetField<int>(link.Server, "earlyGeneIndex"));

            link.Deliver(link.Server, datagrams[0]);
            Assert.True(data.AsSpan().SequenceEqual(Assert.Single(BlockRecorder.Instance.Take(link.Server)).Data));
            Assert.Equal(0, GetEarlyGeneCount(link.Server));
            Assert.Same(genes, GetField<Array?>(link.Server, "earlyGenes"));

            link.Server.CleanTransmission();
            Assert.Null(GetField<Array?>(link.Server, "earlyGenes"));
            Assert.Equal(0, GetField<int>(link.Server, "earlyGeneIndex"));
        }
    }

    [Fact]
    public void TheArrayIsReleasedTogetherWithTheLastGeneThatHasWaitedTooLong()
    {
        using var link = new Link(this.fixture);
        link.SendBlock(link.Client, CreateData(BlockLength(3)), RequestId);
        var datagrams = link.TakeDatagrams();
        link.Deliver(link.Server, datagrams[1]);
        link.Deliver(link.Server, datagrams[2]);

        // The first gene never arrives. As long as one gene may still wait, the array stays.
        ElapseEarlyGene(link.Server, 1, EarlyGeneRetentionMics + 1);
        link.Server.CleanTransmission();
        Assert.Equal(1, GetEarlyGeneCount(link.Server));
        Assert.NotNull(GetField<Array?>(link.Server, "earlyGenes"));

        // The cleaner that releases the last gene releases the array too, and does not leave it to the next one.
        ElapseEarlyGene(link.Server, 2, EarlyGeneRetentionMics + 1);
        link.Server.CleanTransmission();
        Assert.Equal(0, GetEarlyGeneCount(link.Server));
        Assert.Null(GetField<Array?>(link.Server, "earlyGenes"));
        Assert.Equal(0, GetField<int>(link.Server, "earlyGeneIndex"));
        Assert.All(link.Delivered, x => Assert.Equal(1, x.Owner!.ReferenceCount));
    }

    [Fact]
    public void AnEarlyGeneIsReturnedAlthoughTheCallbackThrows()
    {
        using var link = new Link(this.fixture);
        var channel = new ResponseChannel<int>(static (_, _) => throw new InvalidOperationException("callback"));
        using var receiver = link.Client.TryCreateReceiveTransmission(TransmissionId, null, channel);
        Assert.NotNull(receiver);
        link.SendBlock(link.Server, CreateData(BlockLength(3)), ResponseId, TransmissionId);
        var datagrams = link.TakeDatagrams();
        link.Deliver(link.Client, datagrams[1]);
        link.Deliver(link.Client, datagrams[2]);
        Assert.Equal(2, GetEarlyGeneCount(link.Client));

        // The last early gene completes the response and calls the callback of the application on this thread.
        var exception = Assert.Throws<InvalidOperationException>(() => link.Deliver(link.Client, datagrams[0]));
        Assert.Equal("callback", exception.Message);
        Assert.Equal(0, GetEarlyGeneCount(link.Client));
        Assert.Equal(3, link.Delivered.Count);
        Assert.All(link.Delivered, x => Assert.Equal(1, x.Owner!.ReferenceCount));
    }

    [Fact]
    public void AClosedServerConnectionKeepsNoEarlyGene()
    {
        using var link = new Link(this.fixture);
        GetField<ServerConnection.GoshujinClass>(link.Terminal, "serverConnections").Add(link.Server); // Only a registered connection changes its state.
        const int Length = 20;
        var frame = BytePool.Default.Rent(Length).AsMemory(0, Length); // A following gene without its frame type, as the connection passes it on.
        try
        {
            frame.Span.Clear();
            BitConverter.TryWriteBytes(frame.Span, TransmissionId);
            BitConverter.TryWriteBytes(frame.Span.Slice(4), (ushort)DataControl.Valid);
            BitConverter.TryWriteBytes(frame.Span.Slice(6), 1);
            link.Server.ProcessReceive_FollowingGene(frame);
            Assert.Equal(1, GetEarlyGeneCount(link.Server));
            link.Server.Dispose();
            Assert.True(link.Server.IsClosedOrDisposed);
            Assert.Equal(0, GetEarlyGeneCount(link.Server));

            // A gene that was authenticated before the connection was closed arrives here afterwards. Nothing would release it any more.
            link.Server.ProcessReceive_FollowingGene(frame);
            Assert.Equal(0, GetEarlyGeneCount(link.Server));
            Assert.Equal(1, frame.Owner!.ReferenceCount);
        }
        finally
        {
            frame.Return();
        }
    }

    #endregion

    #region Knock

    [Theory]
    [InlineData(true)] // The peer answers every knock until the interval is long, and the following knocks are lost.
    [InlineData(false)] // Every knock is lost until the interval is long, and the peer answers the following ones.
    public Task TheKnockIntervalRestartsWhenTheAnswersStopAndWhenTheyReturn(bool answeredFirst)
        => ObservePace(3, () => this.ObserveRestart(answeredFirst));

    [Fact]
    public Task TheFirstKnockIntervalIsHalfOfTheLongestForAShortTimeout()
        => ObservePace(10, async () =>
        {
            // The longest interval is a quarter of the timeout, 100 ms, and the first one is half of it, 50 ms, instead of the usual 100 ms.
            var times = await this.ObserveKnocks(TimeSpan.FromMilliseconds(400), x => x.Count < 2, _ => true);
            return times.Count >= 2 && times[1] < TimeSpan.FromMilliseconds(80) ? null : Describe(times);
        });

    [Fact]
    public Task TheLongestKnockIntervalIsAQuarterOfTheTransmissionTimeout()
        => ObservePace(5, async () =>
        {
            const int Knocks = 7;
            var times = await this.ObserveKnocks(TimeSpan.FromSeconds(1), x => x.Count < Knocks, _ => true);

            // The 7th knock follows after 100 + 200 + 4 x 250 = 1,300 ms. With half of the timeout it would follow after 100 + 200 + 400 + 3 x 500 = 2,200 ms,
            // with a third after 100 + 200 + 4 x 333 = 1,632 ms, and with an eighth after 62 + 5 x 125 = 687 ms.
            return times.Count >= Knocks && times[Knocks - 1] >= TimeSpan.FromMilliseconds(1_000) && times[Knocks - 1] <= TimeSpan.FromMilliseconds(1_600)
                ? null
                : Describe(times);
        });

    [Fact]
    public Task AnsweringEveryFourthKnockKeepsTheConnectionOpen()
        => ObservePace(3, this.ObserveEveryFourthAnswer);

    #endregion

    #region ResponseStream

    [Fact]
    public async Task AbandoningAResponseStreamCancelsItsCompletionOnTheServer()
    {
        using var link = new Link(this.fixture);
        var started = new TaskCompletionSource<NetResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiver = link.Client.TryCreateReceiveTransmission(TransmissionId, started);
        Assert.NotNull(receiver);
        var (transmission, stream) = await QueueStream(link.Server);
        Assert.True(transmission.GeneSerialMax > 2);
        Assert.Equal(ProcessSendResult.Remaining, transmission.ProcessSingleSend(link.Sender));
        Assert.Equal(ProcessSendResult.Remaining, transmission.ProcessSingleSend(link.Sender));
        foreach (var x in link.TakeDatagrams())
        {
            link.Deliver(link.Client, x);
        }

        // The handler has written the whole stream and waits until the client has acknowledged it.
        var response = await started.Task.WaitAsync(WaitLimit, TestToken);
        Assert.Equal(NetResult.Success, response.Result);
        var completion = stream.Complete(TestToken);

        // The client reads a part of the stream and abandons it by canceling a read.
        var reader = new ReceiveStream(receiver, response.DataId, response.Additional);
        Assert.Equal((NetResult.Success, 100), await reader.Receive(new byte[100], TestToken));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Equal((NetResult.Canceled, 0), await reader.Receive(new byte[100], cancellation.Token));
        Assert.True(receiver.IsDisposed);
        Assert.Equal(2, receiver.SuccessiveReceivedPosition);
        Assert.Equal(0, receiver.AdvertiseReceivePosition()); // The window that its acknowledgements report from now on.
        Assert.False(completion.IsCompleted);

        // The acknowledgement of the two genes is sent after that, and the rest of the stream has not been sent.
        link.DeliverAcks(link.Client, link.Server);
        Assert.True(transmission.IsDisposed);
        Assert.Equal(NetResult.Canceled, await completion.WaitAsync(WaitLimit, TestToken));
        Assert.Equal(ProcessSendResult.Complete, transmission.ProcessSingleSend(link.Sender));
        Assert.Equal(2, link.Server.SendCount);
        Assert.Equal(0, link.Server.SendTransmissionsCount);
    }

    [Fact]
    public async Task AResponseStreamIsDiscardedWhenItsReaderGaveUp()
    {
        using var link = new Link(this.fixture);
        var (transmission, stream) = await QueueStream(link.Server);
        Assert.True(transmission.GeneSerialMax > 2);
        Assert.Equal(ProcessSendResult.Remaining, transmission.ProcessSingleSend(link.Sender));
        Assert.Equal(ProcessSendResult.Remaining, transmission.ProcessSingleSend(link.Sender));
        Assert.Equal(2, link.Server.SendCount);

        // The handler has written the whole stream and waits until the client has acknowledged it.
        var completion = stream.Complete(TestToken);
        Assert.False(completion.IsCompleted);

        // The reader gave up after the first gene. Its transmission is gone: it acknowledges the second gene without keeping it, and reports the window 0.
        Acknowledge(link.Server, transmission.TransmissionId, 0, 1, 1..2);
        Assert.True(transmission.IsDisposed);
        Assert.Equal(NetResult.Canceled, await completion.WaitAsync(WaitLimit, TestToken));

        // The rest of the stream is not sent, and nothing is left of it.
        Assert.Equal(ProcessSendResult.Complete, transmission.ProcessSingleSend(link.Sender));
        Assert.Equal(2, link.Server.SendCount);
        Assert.Equal(2, link.TakeDatagrams().Length);
        Assert.Equal(0, link.Server.GetCongestionControl().NumberInFlight);
        Assert.Equal(0, link.Server.SendTransmissionsCount);
    }

    [Fact]
    public async Task AResponseStreamThatWasDiscardedBeforeItsCompletionReportsCanceled()
    {
        using var link = new Link(this.fixture);
        var (transmission, stream) = await QueueStream(link.Server);
        Assert.Equal(ProcessSendResult.Remaining, transmission.ProcessSingleSend(link.Sender));
        Assert.Equal(ProcessSendResult.Remaining, transmission.ProcessSingleSend(link.Sender));

        // The same acknowledgement as in the test above, but it arrives after the last Send() and before Complete().
        // The reader gave up in both cases and the connection is open, so the handler should get the same result.
        Acknowledge(link.Server, transmission.TransmissionId, 0, 1, 1..2);
        Assert.True(transmission.IsDisposed);
        Assert.Equal(NetResult.Canceled, await stream.Complete(TestToken).WaitAsync(WaitLimit, TestToken));
    }

    [Fact]
    public async Task AnIncompleteResponseStreamThatWasDiscardedReportsCanceled()
    {
        using var link = new Link(this.fixture);
        var transmission = link.Server.TryCreateSendTransmission(TransmissionId);
        Assert.NotNull(transmission);
        Assert.Equal(NetResult.Success, transmission.SendStream(StreamLength));
        var stream = new SendStream(transmission, StreamLength, ResponseId);
        Assert.Equal(NetResult.Success, await stream.Send(new byte[1], TestToken));

        // The reader gave up after the first gene. Nothing follows that would tell the handler why.
        Acknowledge(link.Server, transmission.TransmissionId, 0, 1);
        Assert.False(transmission.IsDisposed);
        Assert.Equal(NetResult.Canceled, await stream.Complete(TestToken).WaitAsync(WaitLimit, TestToken));
        Assert.True(transmission.IsDisposed);
    }

    [Fact]
    public async Task AResponseStreamIsSentToTheEndWhileItsReaderIsAlive()
    {
        using var link = new Link(this.fixture);
        var (transmission, stream) = await QueueStream(link.Server);
        var genes = transmission.GeneSerialMax;
        Assert.True(genes > 2);
        Assert.Equal(ProcessSendResult.Remaining, transmission.ProcessSingleSend(link.Sender));
        Assert.Equal(ProcessSendResult.Remaining, transmission.ProcessSingleSend(link.Sender));
        var completion = stream.Complete(TestToken);

        // The same genes are acknowledged as by a reader that gave up, but the window is open: the reader still wants the rest.
        Acknowledge(link.Server, transmission.TransmissionId, transmission.MaxReceivePosition, 1, 1..2);
        Assert.False(transmission.IsDisposed);
        Assert.False(completion.IsCompleted);
        while (transmission.ProcessSingleSend(link.Sender) == ProcessSendResult.Remaining)
        {
        }

        Assert.Equal(genes, link.Server.SendCount);
        Acknowledge(link.Server, transmission.TransmissionId, transmission.MaxReceivePosition, genes);
        Assert.Equal(NetResult.Success, await completion.WaitAsync(WaitLimit, TestToken));
        Assert.True(transmission.IsDisposed);
    }

    [Fact]
    public async Task AResponseStreamIsCompletedWhenEveryGeneWasAcknowledged()
    {
        using var link = new Link(this.fixture);
        var (transmission, stream) = await QueueStream(link.Server);
        var genes = transmission.GeneSerialMax;
        while (transmission.ProcessSingleSend(link.Sender) == ProcessSendResult.Remaining)
        {
        }

        Assert.Equal(genes, link.Server.SendCount);
        var completion = stream.Complete(TestToken);
        Assert.False(completion.IsCompleted);

        // A reader that has read the whole stream has released its transmission too, so the window is 0 again. This acknowledgement completes the stream.
        Acknowledge(link.Server, transmission.TransmissionId, 0, genes);
        Assert.True(transmission.IsDisposed);
        Assert.Equal(NetResult.Success, await completion.WaitAsync(WaitLimit, TestToken));
        Assert.Equal(0, link.Server.GetCongestionControl().NumberInFlight);
        Assert.Equal(0, link.Server.SendTransmissionsCount);
    }

    [Fact]
    public async Task ARequestStreamIsSentToTheEndAlthoughItsReaderGaveUp()
    {
        using var link = new Link(this.fixture);
        var (transmission, stream) = await QueueStream(link.Client);
        var genes = transmission.GeneSerialMax;
        Assert.True(genes > 2);
        var sent = transmission.SentTcs!.Task;
        Assert.Equal(ProcessSendResult.Remaining, transmission.ProcessSingleSend(link.Sender));
        Assert.Equal(ProcessSendResult.Remaining, transmission.ProcessSingleSend(link.Sender));

        // The same acknowledgement as for the response stream. The server may respond without reading the request, so the client goes on.
        Acknowledge(link.Client, transmission.TransmissionId, 0, 1, 1..2);
        Assert.False(transmission.IsDisposed);
        Assert.False(sent.IsCompleted);
        while (transmission.ProcessSingleSend(link.Sender) == ProcessSendResult.Remaining)
        {
        }

        Assert.Equal(genes, link.Client.SendCount);
        Assert.Equal(genes, link.TakeDatagrams().Length);
        Assert.False(sent.IsCompleted);

        Acknowledge(link.Client, transmission.TransmissionId, 0, genes);
        Assert.True(transmission.IsDisposed);
        Assert.Equal(NetResult.Success, await sent.WaitAsync(WaitLimit, TestToken));
        stream.Dispose(true);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)] // The whole length was written, so the end of the stream is queued.
    [InlineData(true, true)]
    public async Task TheResponseTellsWhyARequestStreamWasDiscarded(bool written, bool responded)
    {
        using var link = new Link(this.fixture);
        var stream = await DiscardRequestStream(link.Client, written);
        if (responded)
        {
            Respond();
        }

        var completion = stream.Complete(TestToken);
        if (!responded)
        {// The network has delivered the acknowledgement first. The stream does not need its transmission anymore.
            Assert.False(completion.IsCompleted);
            Assert.Equal(0, link.Client.SendTransmissionsCount);
            Respond();
        }

        Assert.Equal(NetResult.NotAuthenticated, await completion.WaitAsync(WaitLimit, TestToken));
        Assert.Equal(0, link.Client.SendTransmissionsCount);
        Assert.Equal(0, link.Client.ReceiveTransmissionsCount);

        void Respond()
        {// The service has rejected the call.
            link.SendBlock(link.Server, [], (ulong)NetResult.NotAuthenticated, stream.SendTransmission.TransmissionId);
            link.Deliver(link.Client, Assert.Single(link.TakeDatagrams()));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADiscardedRequestStreamWithoutAResponseIsCanceled(bool written)
    {
        using var link = new Link(this.fixture);
        var stream = await DiscardRequestStream(link.Client, written);
        var completion = stream.Complete(TestToken);
        Assert.False(completion.IsCompleted);

        // The client waits as long as for the response to another request.
        var receiver = Assert.Single(GetReceivers(link.Client));
        receiver.ReceivedOrDisposedMics -= Mics.FromSeconds(10);
        link.Client.CleanTransmission();
        Assert.False(receiver.IsDisposed);
        receiver.ReceivedOrDisposedMics -= Mics.FromSeconds(10);
        stream.SendTransmission.AckedMics -= Mics.FromSeconds(10);
        link.Client.CleanTransmission();
        Assert.Equal(NetResult.Canceled, await completion.WaitAsync(WaitLimit, TestToken));
        Assert.Equal(0, link.Client.SendTransmissionsCount);
        Assert.Equal(0, link.Client.ReceiveTransmissionsCount);
    }

    #endregion

    private static int BlockLength(int genes)
        => FirstGeneFrame.MaxGeneLength + ((genes - 2) * FollowingGeneFrame.MaxGeneLength) + 100; // A full first gene, full following genes, and a last gene of 100 bytes.

    private static byte[] CreateData(int length, int seed = 0)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static async Task<(SendTransmission Transmission, SendStream Stream)> QueueStream(Connection connection, byte[]? data = null)
    {// A stream whose whole length is written: its end is queued, and no gene has been sent.
        var transmission = connection.TryCreateSendTransmission(TransmissionId);
        Assert.NotNull(transmission);
        Assert.Equal(NetResult.Success, transmission.SendStream(StreamLength));
        var stream = new SendStream(transmission, StreamLength, ResponseId);
        Assert.Equal(NetResult.Success, await stream.Send(data ?? new byte[StreamLength], TestToken));
        Assert.Equal(NetTransmissionMode.StreamCompleted, transmission.Mode);
        return (transmission, stream);
    }

    private static void Acknowledge(Connection connection, uint transmissionId, int maxReceivePosition, int successiveReceivedPosition, params Range[] ranges)
    {// An acknowledgement frame without its type, as the connection passes it on.
        var length = 14 + (ranges.Length * 8);
        var frame = BytePool.Default.Rent(length).AsMemory(0, length);
        try
        {
            var span = frame.Span;
            BitConverter.TryWriteBytes(span, maxReceivePosition);
            BitConverter.TryWriteBytes(span.Slice(4), transmissionId);
            BitConverter.TryWriteBytes(span.Slice(8), successiveReceivedPosition);
            BitConverter.TryWriteBytes(span.Slice(12), (ushort)ranges.Length);
            span = span.Slice(14);
            foreach (var x in ranges)
            {
                BitConverter.TryWriteBytes(span, x.Start.Value);
                BitConverter.TryWriteBytes(span.Slice(4), x.End.Value);
                span = span.Slice(8);
            }

            connection.ProcessReceive_Ack(frame);
        }
        finally
        {
            frame.Return();
        }
    }

    private static void AnswerKnock(Connection connection, uint transmissionId, int maxReceivePosition)
    {// A knock response frame without its type, as the connection passes it on.
        var frame = BytePool.Default.Rent(8).AsMemory(0, 8);
        try
        {
            BitConverter.TryWriteBytes(frame.Span, transmissionId);
            BitConverter.TryWriteBytes(frame.Span.Slice(4), maxReceivePosition);
            connection.ProcessReceive_KnockResponse(frame);
        }
        finally
        {
            frame.Return();
        }
    }

    private static async Task<SendStream> DiscardRequestStream(ClientConnection connection, bool written)
    {// The peer has received the first gene and discards the stream.
        const int Length = 100;
        var (result, stream) = connection.SendStream(Length);
        Assert.Equal(NetResult.Success, result);
        Assert.Equal(NetResult.Success, await stream!.Send(new byte[written ? Length : 1], TestToken));
        var transmission = stream.SendTransmission;
        Assert.Equal(written ? NetTransmissionMode.StreamCompleted : NetTransmissionMode.Stream, transmission.Mode);
        Acknowledge(connection, transmission.TransmissionId, 0, written ? 0 : 1);
        Assert.Equal(written, transmission.IsDisposed);
        return stream;
    }

    private static async Task<SendStream> FillWindow(ClientConnection connection)
    {// The window of a short stream is two datagrams. The next Send() waits and knocks.
        var (result, stream) = connection.SendStream(100);
        Assert.Equal(NetResult.Success, result);
        Assert.Equal(NetResult.Success, await stream!.Send(new byte[1], TestToken));
        Assert.Equal(NetResult.Success, await stream.Send(new byte[1], TestToken));
        Assert.Equal(2, stream.SendTransmission.MaxReceivePosition);
        return stream;
    }

    /// <summary>
    /// Repeats an observation of real intervals. A machine that stalls distorts one attempt, and a wrong rule fails every attempt.
    /// </summary>
    /// <param name="attempts">The largest number of attempts.</param>
    /// <param name="observe">Returns <see langword="null"/> if the pace was as expected, and otherwise the description of what was seen.</param>
    private static async Task ObservePace(int attempts, Func<Task<string?>> observe)
    {
        var failures = new List<string>();
        while (failures.Count < attempts)
        {
            if (await observe() is not { } failure)
            {
                return;
            }

            failures.Add(failure);
        }

        Assert.Fail(string.Join(Environment.NewLine, failures));
    }

    private static string Describe(List<TimeSpan> times)
        => $"Knocks after {string.Join(", ", times.Select(x => (int)x.TotalMilliseconds))} ms.";

    private static int CountKnocks(PacketTerminal packets, Connection connection)
        => PacketTerminalAccess.GetPackets(packets).Count(x => ReadFrameType(connection, x.MemoryOwner) == FrameType.Knock); // No thread processes the terminal, so the frames stay in it.

    private static FrameType ReadFrameType(Connection connection, BytePool.RentedMemory datagram)
    {// The datagram belongs to its queue and stays encrypted: a copy is decrypted.
        var span = datagram.Span.ToArray().AsSpan();
        var salt = BitConverter.ToUInt32(span.Slice(4));
        var nonce = BitConverter.ToUInt64(span.Slice(PacketHeader.Length));
        span = span.Slice(PacketHeader.Length + ProtectedPacket.Length);
        Assert.True(connection.TryDecrypt(salt, nonce, span, span.Length, out var written));
        Assert.True(written >= sizeof(ushort));
        return (FrameType)BitConverter.ToUInt16(span);
    }

    private static int GetEarlyGeneCount(Connection connection)
        => GetField<int>(connection, "earlyGeneCount");

    private static void ElapseEarlyGene(Connection connection, int position, long mics)
    {// Moves the arrival of the gene at this position, which waits for its first gene, into the past.
        var genes = GetField<Array>(connection, "earlyGenes");
        for (var i = 0; i < genes.Length; i++)
        {
            var gene = genes.GetValue(i)!; // A copy of the structure.
            var type = gene.GetType();
            if ((int)type.GetField("DataPosition")!.GetValue(gene)! == position &&
                ((BytePool.RentedMemory)type.GetField("Memory")!.GetValue(gene)!).IsRented)
            {
                var field = type.GetField("ReceivedMics")!;
                field.SetValue(gene, (long)field.GetValue(gene)! - mics);
                genes.SetValue(gene, i);
                return;
            }
        }

        Assert.Fail($"No gene waits at the position {position}.");
    }

    private static ReceiveTransmission[] GetReceivers(Connection connection)
        => [.. GetField<ReceiveTransmission.GoshujinClass>(connection, "receiveTransmissions")];

    private static T GetField<T>(object target, string name)
    {
        for (var type = target.GetType(); type is not null; type = type.BaseType)
        {
            if (type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) is { } field)
            {
                return (T)field.GetValue(target)!;
            }
        }

        throw new MissingFieldException(target.GetType().FullName, name);
    }

    private static void PrepareSender(NetSender sender)
        => typeof(NetSender).GetMethod("Prepare", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sender, null);

    private async Task<string?> ObserveRestart(bool answeredFirst)
    {
        // The longest interval is a quarter of the timeout, 800 ms, which the doubling reaches exactly: 100, 200, 400, 800.
        // It has been reached when 800 ms have passed between two knocks. The wait after the later one is 800 ms too, and from this knock on the answers change.
        var longInterval = TimeSpan.FromMilliseconds(600);
        var changed = -1; // The index of the first knock that is treated differently.
        var times = await this.ObserveKnocks(
            TimeSpan.FromMilliseconds(3_200),
            x => changed < 0 || x.Count < changed + 5,
            x =>
            {
                if (changed < 0 && x.Count >= 2 && x[^1] - x[^2] >= longInterval)
                {
                    changed = x.Count - 1;
                }

                return (changed < 0) == answeredFirst;
            });

        // Without the doubling, the interval would not have reached 800 ms.
        var text = Describe(times) + $" The answers changed at number {changed + 1}.";
        if (changed < 0 || times.Count < changed + 5)
        {
            return text;
        }

        // The writer notices the change when the wait of 800 ms has passed, and the knock after that follows after 100 ms instead of 800 ms.
        var restarted = times[changed + 2] - times[changed + 1];

        // The interval doubles again, because the following knocks are treated alike: 100 + 200 + 400 = 700 ms for three of them, and not 300 ms.
        var backedOff = times[changed + 4] - times[changed + 1];
        return restarted < TimeSpan.FromMilliseconds(450) && backedOff > TimeSpan.FromMilliseconds(500) ? null : text;
    }

    private async Task<string?> ObserveEveryFourthAnswer()
    {
        // The longest interval is a quarter of the timeout, 300 ms.
        var timeout = TimeSpan.FromMilliseconds(1_200);
        using var link = new Link(this.fixture, new() { MaxStreamLength = 1_000, TransmissionTimeout = timeout, });
        var connection = link.Client;
        GetField<ClientConnection.GoshujinClass>(link.Terminal, "clientConnections").Add(connection); // Only a registered connection changes its state.
        var stream = await FillWindow(connection);
        var transmission = stream.SendTransmission;
        var window = transmission.MaxReceivePosition;

        // The peer reads nothing, and three of four knocks or their answers are lost: only the 2nd, 6th, 10th, ... knock is answered.
        // The wait after an answered knock was chosen before it, 300 ms. The interval then starts again twice, because of the answer and because of the next knock without one, and doubles:
        // an answer arrives every 300 + 100 + 100 + 200 = 700 ms, within the timeout of 1,200 ms.
        // An interval of up to half of the timeout that is not shortened by an answer would take 400 + 600 + 100 + 200 = 1,300 ms, and the connection would be closed.
        var pending = stream.Send(new byte[1], TestToken);
        var seen = 0;
        var answered = 0;
        var observation = timeout * 3;
        var started = Stopwatch.GetTimestamp();
        while (!pending.IsCompleted && Stopwatch.GetElapsedTime(started) < observation)
        {
            var knocks = CountKnocks(link.Packets, connection);
            while (seen < knocks)
            {
                if ((++seen % 4) == 2)
                {
                    AnswerKnock(connection, transmission.TransmissionId, window);
                    answered++;
                }
            }

            await Task.Delay(1, TestToken);
        }

        var text = $"{seen} knocks and {answered} answers in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms.";
        var open = !pending.IsCompleted && connection.IsOpen && !transmission.IsDisposed && answered >= 3; // After 100, 600, 1,300, 2,000, 2,700 and 3,400 ms.
        stream.Dispose(true);
        Assert.Equal(NetResult.Closed, await pending.WaitAsync(WaitLimit, TestToken));
        return open ? null : text;
    }

    private async Task<List<TimeSpan>> ObserveKnocks(TimeSpan transmissionTimeout, Func<List<TimeSpan>, bool> goOn, Func<List<TimeSpan>, bool> answer)
    {// Lets a writer with a full window knock, and returns when each knock was seen. An answer reports the unchanged window.
        using var link = new Link(this.fixture, new() { MaxStreamLength = 1_000, TransmissionTimeout = transmissionTimeout, });
        var connection = link.Client;
        var stream = await FillWindow(connection);
        var transmission = stream.SendTransmission;
        var window = transmission.MaxReceivePosition;
        connection.LastEventMics = Mics.FastSystem + Mics.FromSeconds(100); // Only the pace of the knocks is observed, so nothing times out.

        var times = new List<TimeSpan>();
        var started = Stopwatch.GetTimestamp();
        var pending = stream.Send(new byte[1], TestToken);
        while (goOn(times) && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(8))
        {
            var knocks = CountKnocks(link.Packets, connection);
            if (knocks > times.Count)
            {
                var now = Stopwatch.GetElapsedTime(started);
                while (times.Count < knocks)
                {
                    times.Add(now);
                }

                if (answer(times))
                {
                    Assert.True(transmission.ProcessReceive_KnockResponse(window));
                }
            }

            await Task.Delay(1, TestToken);
        }

        Assert.False(pending.IsCompleted);
        stream.Dispose(true);
        Assert.Equal(NetResult.Closed, await pending.WaitAsync(WaitLimit, TestToken));
        return times;
    }

    private sealed record Block(ServerConnection Connection, uint TransmissionId, byte[] Data);

    private sealed class BlockRecorder : INetResponder
    {// Keeps the requests that arrive at a server connection. It does not respond.
        public static readonly BlockRecorder Instance = new();

        private readonly Lock lockObject = new();
        private readonly List<Block> blocks = [];

        public ulong DataId => RequestId;

        public void Respond(TransmissionContext transmissionContext)
        {
            var block = new Block(transmissionContext.ServerConnection, transmissionContext.TransmissionId, transmissionContext.RentMemory.Memory.ToArray());
            transmissionContext.Return();
            using (this.lockObject.EnterScope())
            {
                this.blocks.Add(block);
            }
        }

        public Block[] Take(ServerConnection connection)
        {// The requests that have arrived on the connection since the last call.
            using (this.lockObject.EnterScope())
            {
                var taken = this.blocks.Where(x => ReferenceEquals(x.Connection, connection)).ToArray();
                this.blocks.RemoveAll(x => ReferenceEquals(x.Connection, connection));
                return taken;
            }
        }
    }

    private sealed class Link : IDisposable
    {// The client side and the server side of one connection. No thread sends or receives for them:
     // what they send waits in the sender and in the packet terminal, and the test delivers it.
        private readonly List<BytePool.RentedMemory> sent = [];
        private readonly List<BytePool.RentedMemory> delivered = [];
        private int forwarded;

        public Link(NetFixture fixture, ConnectionAgreement? agreement = null)
        {
            var unit = fixture.NetUnit;
            var logService = unit.ServiceProvider.GetRequiredService<LogUnit>().RootLogService;
            this.Terminal = new(unit.ServiceProvider, unit.NetTerminal);
            this.Packets = new(unit.NetBase, unit.NetTerminal, logService.GetLogger<PacketTerminal>());
            this.Client = new(this.Packets, this.Terminal, 12345, Alternative.NetNode, new(0, new IPEndPoint(IPAddress.Loopback, 12345)));
            this.Client.Initialize(agreement ?? new() { MaxStreamLength = 1_000_000, }, new byte[Connection.EmbryoSize]);
            this.Server = new(this.Client);
            this.Sender = new(unit.NetTerminal, unit.NetBase, logService.GetLogger<NetSender>());
            PrepareSender(this.Sender);
        }

        public ConnectionTerminal Terminal { get; }

        public PacketTerminal Packets { get; }

        public ClientConnection Client { get; }

        public ServerConnection Server { get; }

        public NetSender Sender { get; }

        /// <summary>
        /// Gets the copies of the datagrams that were delivered. A copy that nothing keeps has one reference, the one of this list.
        /// </summary>
        public IReadOnlyList<BytePool.RentedMemory> Delivered => this.delivered;

        public (SendTransmission Transmission, TaskCompletionSource<NetResult> Sent) SendBlock(Connection connection, byte[] data, ulong dataId, uint transmissionId = 0)
        {// Queues the block and sends every gene once.
            var transmission = transmissionId == 0 ? connection.TryCreateSendTransmission() : connection.TryCreateSendTransmission(transmissionId);
            Assert.NotNull(transmission);
            var completion = new TaskCompletionSource<NetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var memory = BytePool.Default.Rent(data.Length).AsMemory(0, data.Length);
            try
            {
                data.CopyTo(memory.Span);
                Assert.Equal(NetResult.Success, transmission.SendBlock(0, dataId, memory, completion));
            }
            finally
            {
                memory.Return();
            }

            while (transmission.ProcessSingleSend(this.Sender) == ProcessSendResult.Remaining)
            {
            }

            return (transmission, completion);
        }

        public BytePool.RentedMemory[] TakeDatagrams()
        {// The datagrams that were sent since the last call, in the order of sending. They stay encrypted.
            var queue = GetField<Queue<NetSender.Item>>(this.Sender, "itemsIpv4");
            var datagrams = new BytePool.RentedMemory[queue.Count];
            for (var i = 0; i < datagrams.Length; i++)
            {
                datagrams[i] = queue.Dequeue().MemoryOwner;
                this.sent.Add(datagrams[i]);
            }

            return datagrams;
        }

        public BytePool.RentedMemory Deliver(Connection receiver, BytePool.RentedMemory datagram)
        {// A connection decrypts a datagram in place, and the sender may send this one again: the receiver gets a copy, as from the socket.
            var copy = PacketPool.Rent().AsMemory(0, datagram.Length);
            datagram.Span.CopyTo(copy.Span);
            this.delivered.Add(copy);
            receiver.ProcessReceive(copy);
            return copy;
        }

        public BytePool.RentedMemory[] SendAcks(Connection connection)
        {// Sends the acknowledgements of the connection without their delay. Only one side has acknowledgements waiting in these tests.
            connection.AckMics = 0;
            PrepareSender(this.Sender);
            this.Terminal.AckQueue.ProcessSend(this.Sender);
            return this.TakeDatagrams();
        }

        public void DeliverAcks(Connection from, Connection to)
        {// A complete burst is acknowledged at once by a frame of its own, and the genes of a block or a stream by a frame that waits for more of them.
            var frames = PacketTerminalAccess.GetPackets(this.Packets);
            while (this.forwarded < frames.Length)
            {
                this.Deliver(to, frames[this.forwarded++].MemoryOwner);
            }

            foreach (var x in this.SendAcks(from))
            {
                this.Deliver(to, x);
            }
        }

        public void Dispose()
        {
            this.Server.Dispose();
            this.Client.Dispose();
            foreach (var x in this.delivered)
            {
                x.Return();
            }

            foreach (var x in this.sent)
            {
                x.Return();
            }

            this.Sender.Stop();
            this.Packets.Stop();
        }
    }
}
