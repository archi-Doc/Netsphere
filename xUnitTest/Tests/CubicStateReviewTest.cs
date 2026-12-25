// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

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
/// The state of <see cref="CubicCongestionControl"/> around a round of timeout retransmissions:<br/>
/// what a reduction is judged by, how long it can be taken back, and what slow start keeps of its state.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class CubicStateReviewTest : IDisposable
{
    private const double Window = 64d; // Above the initial window: a reduction sets the slow start threshold.
    private const double Reduced = 51.2d; // Window * 0.8
    private const double MaxWindow = 10_000d;

    private readonly NetFixture fixture;
    private readonly ClientConnection connection;
    private readonly SendTransmission transmission;
    private readonly NetSender sender;
    private readonly NetSender idleSender; // It has no capacity: a controller cannot resend through it, whatever time a test takes.

    public CubicStateReviewTest(NetFixture fixture)
    {
        this.fixture = fixture;
        var terminal = this.fixture.NetUnit.NetTerminal;
        this.connection = new ClientConnection(terminal.PacketTerminal, terminal.ConnectionTerminal, 12346, Alternative.NetNode, new(0, new IPEndPoint(IPAddress.Loopback, 12346)));
        this.connection.Initialize(new ConnectionAgreement(), new byte[Connection.EmbryoSize]);
        this.transmission = new SendTransmission(this.connection, 43);
        this.sender = this.CreateSender();
        this.idleSender = this.CreateSender();
        PrepareSender(this.sender);
    }

    public void Dispose()
    {
        this.sender.Stop();
        this.idleSender.Stop();
        this.transmission.Dispose();
        this.connection.Dispose();
    }

    [Fact]
    public void AnAcknowledgementBetweenARoundAndItsJudgementKeepsTheReductionRevocable()
    {// The failures of a round are judged by the next call. An Ack frame that the receive thread processes in between must not turn them into detected loss.
        var control = this.CreateControl();
        var genes = this.SendGenes(control, 4);

        this.StartRound(control, genes, 100_000);
        Assert.Equal(1, GetField<int>(control, "silentRounds"));
        Assert.Equal(4, this.connection.ResendCount);

        // The acknowledgement of a resent gene: no round-trip sample.
        Assert.Null(genes[0].Dispose(true));
        Assert.Equal(0, GetField<int>(control, "silentRounds"));

        control.Process(this.idleSender, 0, 0);
        Assert.Equal(Reduced, GetField<double>(control, "cwnd"), 9);
        Assert.Equal(Reduced, GetField<double>(control, "ssthresh"), 9);
        Assert.True(GetField<bool>(control, "slowstart")); // A reduction that follows a round keeps the flag: the undo and the rule for an interrupted path rely on it.
        Assert.Equal(Window, GetField<double>(control, "undoCwnd"));
        Assert.True(GetField<long>(control, "undoMics") >= 100_000);

        // The first gene that was sent once shows that the round trip is longer than the round had waited: the reduction is taken back.
        control.AddRtt(200_000);
        Assert.Equal(Window, GetField<double>(control, "cwnd"));
        Assert.Equal(MaxWindow, GetField<double>(control, "ssthresh"));
        Assert.True(GetField<bool>(control, "slowstart"));
        Assert.Equal(0L, GetField<long>(control, "undoMics"));
        DisposeGenes(genes);
    }

    [Fact]
    public void AnAcknowledgementBetweenARoundAndItsJudgementDoesNotReduceTheWindowAgain()
    {// Nothing was acknowledged between the reduction and the next round: the failures of that round belong to the same interruption,
        // also when the first acknowledgement arrives before they are judged.
        var control = this.CreateControl();
        var genes = this.SendGenes(control, 4);

        this.StartRound(control, genes, 100_000);
        control.Process(this.idleSender, 0, 0);
        Assert.Equal(Reduced, GetField<double>(control, "cwnd"), 9);
        Assert.False(GetField<bool>(control, "acknowledged"));

        // The second round in a row: the path is interrupted.
        this.StartRound(control, genes, 1_000_000);
        Assert.Equal(2, GetField<int>(control, "silentRounds"));
        Assert.Equal(8, this.connection.ResendCount);

        // The path answers again. Slow start had not found the capacity, so it continues from the reduced window.
        Assert.Null(genes[0].Dispose(true));
        Assert.True(GetField<bool>(control, "acknowledged"));
        Assert.Equal(MaxWindow, GetField<double>(control, "ssthresh"));

        for (var i = 0; i < 3; i++)
        {
            control.Process(this.idleSender, 0, 0);
            Assert.Equal(Reduced, GetField<double>(control, "cwnd"), 9);
            Assert.Equal(MaxWindow, GetField<double>(control, "ssthresh"));
        }

        // The state before the first reduction is still kept, with the longest wait of the two rounds.
        Assert.Equal(Window, GetField<double>(control, "undoCwnd"));
        Assert.True(GetField<long>(control, "undoMics") >= 1_000_000);
        DisposeGenes(genes);
    }

    [Theory]
    [InlineData(false, Window)] // The gene was sent right after the round: it tells the round-trip time of that exchange.
    [InlineData(true, Reduced)] // The gene was sent three seconds after the round: its round-trip time tells nothing about it, and the reduction stays.
    public void AReductionIsTakenBackOnlyByAGeneOfTheSameExchange(bool later, double expected)
    {
        var control = this.CreateControl();
        var genes = this.SendGenes(control, 4);
        this.StartRound(control, genes, 100_000);
        control.Process(this.idleSender, 0, 0);
        Assert.Equal(Reduced, GetField<double>(control, "cwnd"), 9);
        Assert.NotEqual(0L, GetField<long>(control, "undoMics"));

        if (later)
        {// The round started three seconds ago.
            Shift(control, "resendMics", 3_000_000);
        }

        control.AddRtt(200_000);
        Assert.Equal(expected, GetField<double>(control, "cwnd"), 9);
        Assert.Equal(later ? Reduced : MaxWindow, GetField<double>(control, "ssthresh"), 9);
        Assert.Equal(0L, GetField<long>(control, "undoMics")); // Either way the kept state is used up.
        DisposeGenes(genes);
    }

    [Theory]
    [InlineData(false, Window)] // The next round of the same exchange: the state before the first reduction stays.
    [InlineData(true, Reduced)] // A round of a later exchange: the earlier reduction stays, and the state before this round is kept instead.
    public void ARoundOfALaterExchangeKeepsItsOwnState(bool later, double expected)
    {
        var control = this.CreateControl();
        var genes = this.SendGenes(control, 4);
        this.StartRound(control, genes, 100_000);
        control.Process(this.idleSender, 0, 0);
        Assert.Equal(Window, GetField<double>(control, "undoCwnd"));

        // The resent genes are acknowledged, which gives no round-trip sample, so the kept state is not used up.
        SetField(control, "acknowledged", true);
        if (later)
        {
            Shift(control, "resendMics", 3_000_000);
        }

        this.StartRound(control, genes, 1_000_000);
        control.Process(this.idleSender, 0, 0);
        Assert.Equal(Reduced * 0.8d, GetField<double>(control, "cwnd"), 9);
        Assert.Equal(expected, GetField<double>(control, "undoCwnd"), 9);

        // The timeout was too short for this round: the window returns to the kept one.
        control.AddRtt(2_000_000);
        Assert.Equal(expected, GetField<double>(control, "cwnd"), 9);
        DisposeGenes(genes);
    }

    [Fact]
    public void TheSlowStartThatIsRestoredStartsHyStartAgain()
    {// The round-trip times before the delay of the path grew say nothing about a queue on it now.
        var control = this.CreateControl();
        var genes = this.SendGenes(control, 40); // More than half of the window: it is in use.

        // Conservative slow start was in its last round when the path fell silent.
        SetField(control, "previousMinRtt", 5_000);
        SetField(control, "cssBaselineMinRtt", 9_000);
        SetField(control, "cssRounds", 5);

        this.StartRound(control, genes, 100_000);
        control.Process(this.idleSender, 0, 0);
        Assert.Equal(Reduced, GetField<double>(control, "cwnd"), 9);
        Assert.Equal(5, GetField<int>(control, "cssRounds")); // Nothing was acknowledged: the rounds without a sample are not counted.

        control.AddRtt(200_000);
        Assert.Equal(Window, GetField<double>(control, "cwnd"));
        Assert.True(GetField<bool>(control, "slowstart"));
        Assert.Equal(0, GetField<int>(control, "cssRounds"));
        Assert.Equal(0, GetField<int>(control, "previousMinRtt"));
        Assert.Equal(1, GetField<int>(control, "currentRttSamples")); // The deciding sample is the first one of the new round.
        Assert.Equal(200_000, GetField<int>(control, "currentMinRtt"));

        // A complete round at the longer round-trip time has nothing to compare with: slow start goes on.
        for (var i = 1; i < 8; i++)
        {
            control.AddRtt(200_000);
        }

        this.EndRound(control);
        Assert.True(GetField<bool>(control, "slowstart"));
        Assert.Equal(0, GetField<int>(control, "cssRounds"));
        Assert.Equal(200_000, GetField<int>(control, "previousMinRtt"));
        Assert.Equal(Window, GetField<double>(control, "cwnd"));
        Assert.Equal(MaxWindow, GetField<double>(control, "ssthresh"));
        DisposeGenes(genes);
    }

    [Fact]
    public void ARoundWithoutARoundTripTimeIsNotARoundOfConservativeSlowStart()
    {// While the path is silent, the window is full and the update of the window runs without acknowledgements.
        // Counting these rounds would end slow start during an interruption, and the rule that continues it afterwards would never apply.
        var control = this.CreateControl(16d);
        var genes = this.SendGenes(control, 16);

        Samples(5_000, 8);
        this.EndRound(control);
        Assert.Equal(5_000, GetField<int>(control, "previousMinRtt"));

        // The shortest round trip has become 4 milliseconds longer: conservative slow start begins, and the round of the increase is its first one.
        Samples(9_000, 8);
        this.EndRound(control);
        Assert.Equal(2, GetField<int>(control, "cssRounds"));

        for (var i = 0; i < 10; i++)
        {// Ten round trips pass without a sample.
            this.EndRound(control);
            Assert.Equal(2, GetField<int>(control, "cssRounds"));
            Assert.True(GetField<bool>(control, "slowstart"));
        }

        // A sample of a single gene is enough to count the round: the path answers.
        Samples(9_000, 1);
        this.EndRound(control);
        Assert.Equal(3, GetField<int>(control, "cssRounds"));

        for (var round = 4; round <= 5; round++)
        {
            Samples(9_000, 8);
            this.EndRound(control);
            Assert.Equal(round, GetField<int>(control, "cssRounds"));
            Assert.True(GetField<bool>(control, "slowstart"));
        }

        // The increase has lasted for five rounds with samples: slow start ends, and the count with it.
        Samples(9_000, 8);
        this.EndRound(control);
        Assert.False(GetField<bool>(control, "slowstart"));
        Assert.Equal(0, GetField<int>(control, "cssRounds"));
        DisposeGenes(genes);

        void Samples(int rttMics, int count)
        {
            for (var i = 0; i < count; i++)
            {
                control.AddRtt(rttMics);
            }
        }
    }

    [Fact]
    public void DetectedLossEndsSlowStartAtOnce()
    {// The flag is not left to the next update of the window, which never comes while the window stays unused:
        // a later interruption would resume the slow start that the loss had ended.
        var control = this.CreateControl(40d);
        var genes = this.SendGenes(control, 20); // Less than half of the window.
        Assert.All(genes.Take(16), x => Assert.NotNull(x.Dispose(true)));
        var lostGenes = genes.Skip(16).ToArray();
        foreach (var x in lostGenes)
        {
            control.LossDetected(x);
        }

        PrepareSender(this.sender);
        Elapse(control, lostGenes, this.connection.MinimumRtt * 2);
        control.Process(this.sender, 0, 0);
        Assert.Equal(4, this.connection.ResendCount);
        Assert.True(GetField<bool>(control, "slowstart"));

        // (4 - 1) / 32 = 0.094: the window is reduced, and slow start is over.
        control.Process(this.idleSender, 0, 0);
        Assert.Equal(32d, GetField<double>(control, "cwnd"), 9);
        Assert.Equal(32d, GetField<double>(control, "ssthresh"), 9);
        Assert.False(GetField<bool>(control, "slowstart"));
        Assert.Equal(0L, GetField<long>(control, "undoMics")); // Detected loss: nothing is taken back.

        // Much later the path is interrupted for two rounds during a small exchange, and then it answers again.
        SetField(control, "silentRounds", 2);
        Assert.Null(lostGenes[0].Dispose(true));
        Assert.Equal(0, GetField<int>(control, "silentRounds"));
        Assert.Equal(32d, GetField<double>(control, "ssthresh"), 9);
        Assert.False(GetField<bool>(control, "slowstart"));
        DisposeGenes(genes);
    }

    [Fact]
    public void DetectedLossAfterARoundMakesTheReductionFinal()
    {// A round has started, and before its failures are judged, genes are sent again because their loss was detected: that is evidence of loss, whatever the timeout was.
        var control = this.CreateControl();
        var genes = this.SendGenes(control, 1);
        this.StartRound(control, genes, 100_000);
        Assert.Equal(1, this.connection.ResendCount);
        Assert.Equal(1, GetField<int>(control, "silentRounds"));
        Assert.True(GetField<bool>(control, "roundPending"));

        // The peer reports that later genes arrived and these four did not.
        var others = this.SendGenes(control, 4);
        foreach (var x in others)
        {
            control.LossDetected(x);
        }

        // A single failure of the round does not reduce the window: (1 - 1) / 32. The four genes are sent again in the same call.
        PrepareSender(this.sender);
        Elapse(control, others, this.connection.MinimumRtt * 2);
        control.Process(this.sender, 0, 0);
        Assert.Equal(Window, GetField<double>(control, "cwnd"));
        Assert.Equal(5, this.connection.ResendCount);
        Assert.False(GetField<bool>(control, "roundPending"));

        // (0.87 + 4 - 1) / 32 = 0.12: the reduction follows the detected loss although nothing has been acknowledged since the round.
        control.Process(this.idleSender, 0, 0);
        Assert.Equal(1, GetField<int>(control, "silentRounds"));
        Assert.Equal(Reduced, GetField<double>(control, "cwnd"), 9);
        Assert.Equal(Reduced, GetField<double>(control, "ssthresh"), 9);
        Assert.Equal(0L, GetField<long>(control, "undoMics"));
        Assert.False(GetField<bool>(control, "slowstart"));

        // A long round trip takes nothing back.
        control.AddRtt(10_000_000);
        Assert.Equal(Reduced, GetField<double>(control, "cwnd"), 9);
        Assert.Equal(Reduced, GetField<double>(control, "ssthresh"), 9);
        DisposeGenes(genes);
        DisposeGenes(others);
    }

    [Fact]
    public void AGeneWaitsForOvertakenDatagramsBeforeItIsSentAgain()
    {// The genes of the loss queue are in the order of their detection: while the first one waits, the ones behind it wait as well.
        for (var i = 0; i < 21; i++)
        {
            this.connection.AddRtt(200_000);
        }

        // The wait is limited to half of the margin of the timeout. A frame with a late acknowledgement has raised the timeout to about a second,
        // so the wait of 400 milliseconds applies, and the test does not depend on the speed of the machine.
        this.connection.AddAckFrameRtt(1_000_000);
        Assert.True(this.connection.RetransmissionTimeout - this.connection.SmoothedRtt > 800_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "reorderingMics", 400_000); // The datagrams overtake each other on this path.
        SetField(control, "reorderingCredit", 16);
        var genes = this.SendGenes(control, 5);
        control.LossDetected(genes[1]);
        control.LossDetected(genes[2]);
        var queue = GetField<Queue<SendGene>>(control, "genesLossDetected");

        PrepareSender(this.sender);
        Elapse(control, genes, this.connection.MinimumRtt * 2);
        for (var i = 0; i < 5; i++)
        {
            control.Process(this.sender, 0, 0);
        }

        Assert.Equal(0, this.connection.ResendCount);
        Assert.Equal(2, queue.Count);
        Assert.Same(genes[1], queue.Peek());

        // The wait is over. A controller with this round-trip time resends one gene per call.
        genes[1].LossMics -= 1_000_000;
        genes[2].LossMics -= 1_000_000;
        control.Process(this.sender, 0, 0);
        Assert.Equal(1, this.connection.ResendCount);
        Assert.Equal(SendGene.State.Resent, genes[1].CurrentState);
        Assert.Same(genes[2], queue.Peek());
        control.Process(this.sender, 0, 0);
        Assert.Equal(2, this.connection.ResendCount);
        Assert.Equal(SendGene.State.Resent, genes[2].CurrentState);
        Assert.Empty(queue);

        // A gene that is acknowledged while it waits leaves the queue when its turn comes, and the gene behind it is sent.
        control.LossDetected(genes[3]);
        control.LossDetected(genes[4]);
        genes[3].Dispose(true);
        genes[4].LossMics -= 1_000_000;
        Assert.Equal(2, queue.Count);
        control.Process(this.sender, 0, 0);
        Assert.Equal(3, this.connection.ResendCount);
        Assert.Equal(SendGene.State.Resent, genes[4].CurrentState);
        Assert.Empty(queue);
        DisposeGenes(genes);
    }

    [Theory]
    [InlineData(5_000, false)] // The estimate is at its lower limit: the real round trip may be a fraction of it, so nothing is too early.
    [InlineData(1_000_000, true)] // A moment after the gene was sent again on a path with a round trip of a second: its first datagram was acknowledged, it had only been overtaken.
    public void AnEarlyAcknowledgementIsTakenForAnOvertakenDatagramOnlyAboveTheLowerLimit(int rttMics, bool overtaken)
    {
        var control = this.CreateControl(Window, rttMics);
        this.connection.AddAckFrameRtt(1_000_000); // The timeout is longer than a second, so the second gene does not expire, whatever time the test takes.
        var genes = this.SendGenes(control, 2);
        control.LossDetected(genes[0]);
        PrepareSender(this.sender);
        Elapse(control, genes, rttMics * 2);
        control.Process(this.sender, 0, 0);
        Assert.Equal(1, this.connection.ResendCount);
        Assert.Equal(SendGene.State.Resent, genes[0].CurrentState);

        // The Ack frame of the peer arrives right after the gene was sent again.
        Assert.Null(genes[0].Dispose(true));
        Assert.Equal(overtaken, GetField<int>(control, "reorderingMics") > 0);
        DisposeGenes(genes);
    }

    [Theory]
    [InlineData(0, 4)] // Nothing was measured yet: the default of 100 milliseconds stands for the round trip.
    [InlineData(1_000, 1)] // The estimate is at its lower limit of 5 milliseconds: the acknowledgement may belong to the last datagram, and it ends the backoff.
    [InlineData(5_000, 1)]
    [InlineData(1_000_000, 4)] // Too early for the last datagram: an earlier one was acknowledged, so the gene was sent again although it had arrived. The backoff stays.
    public void AnEarlyAcknowledgementKeepsTheBackoffOnlyAboveTheLowerLimit(int rttMics, int expected)
    {
        if (rttMics != 0)
        {
            this.connection.AddRtt(rttMics);
        }

        this.connection.Taichi = 4;
        this.connection.ProcessAcknowledged(2, Mics.FastSystem - 1_000, true);
        Assert.Equal(expected, this.connection.Taichi);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 1)] // The peer acknowledges a burst as a whole, so one lost packet makes all of its genes wait.
    [InlineData(4, 4)] // The genes of a block are acknowledged one by one.
    public void ARoundCountsABurstAsOneLoss(int count, int losses)
    {// Three losses instead of one reduced the window, unless it was large: with many parallel requests of a few packets, a loss of 1 % kept it at its minimum.
        var control = this.CreateControl();
        this.connection.CongestionControl = control;
        using var request = new SendTransmission(this.connection, 44);
        using (this.connection.ConnectionTerminal.LockSend.EnterScope())
        {// Only this thread sends the genes.
            var length = count == 1 ? 100 : FirstGeneFrame.MaxGeneLength + ((count - 2) * FollowingGeneFrame.MaxGeneLength) + 1;
            var memory = BytePool.Default.Rent(length).AsMemory(0, length);
            Assert.Equal(NetResult.Success, request.SendBlock(0, 0, memory, default));
            memory.Return();
            while (request.ProcessSingleSend(this.sender) == ProcessSendResult.Remaining)
            {
            }

            Assert.Equal(count, control.NumberInFlight);
        }

        SendGene[] genes = count <= NetHelper.BurstGenes
            ? [.. new[] { "gene0", "gene1", "gene2" }.Select(x => GetField<SendGene>(request, x)).Where(x => x is not null)]
            : [.. GetField<SendGene.GoshujinClass>(request, "genes")];
        Assert.Equal(count, genes.Length);
        this.StartRound(control, genes, 100_000);
        Assert.Equal(count, this.connection.ResendCount);
        Assert.Equal((uint)losses, GetField<uint>(control, "deliveryFailure"));

        control.Process(this.idleSender, 0, 0);
        Assert.Equal(losses == 1 ? Window : Reduced, GetField<double>(control, "cwnd"), 9);
    }

    [Theory]
    [InlineData(NetTransmissionMode.Burst, true, true)]
    [InlineData(NetTransmissionMode.Block, true, true)]
    [InlineData(NetTransmissionMode.Burst, false, false)] // The request is given up without a response: nothing is known about its genes.
    [InlineData(NetTransmissionMode.Block, false, false)]
    [InlineData(NetTransmissionMode.Stream, true, false)] // The response to a stream can start before the peer has received all of it.
    public async Task TheGenesOfAnAnsweredRequestAreDelivered(NetTransmissionMode mode, bool answered, bool delivered)
    {// The caller releases a request with its response, which arrives before the acknowledgement if the peer delays the latter.
        // The genes were discarded then, so the window of a connection with many parallel requests hardly grew, and a few losses looked like a high ratio.
        var control = this.CreateControl();
        this.connection.CongestionControl = control;
        using var request = new SendTransmission(this.connection, 44);
        if (mode == NetTransmissionMode.Stream)
        {
            Assert.Equal(NetResult.Success, request.SendStream(1_000));
            Assert.Equal(NetResult.Success, await new SendStream(request, 1_000, 0).Send(new byte[500], TestContext.Current.CancellationToken));
        }
        else
        {
            var length = mode == NetTransmissionMode.Burst ? 3_500 : 8_000; // 3 genes, the maximum of a burst, or 6 genes.
            var memory = BytePool.Default.Rent(length).AsMemory(0, length);
            Assert.Equal(NetResult.Success, request.SendBlock(0, 0, memory, default));
            memory.Return();
        }

        Assert.Equal(mode, request.Mode);
        var genes = request.GeneSerialMax;
        for (var i = 0; i < 100 && control.NumberInFlight < genes; i++)
        {
            request.ProcessSingleSend(this.sender);
        }

        Assert.NotEqual(0, genes);
        Assert.Equal(genes, control.NumberInFlight);
        SetField(control, "silentRounds", 1);
        if (answered)
        {
            request.ProcessReceive_Response();
            Assert.Equal(genes, control.NumberInFlight); // The acknowledgement may still arrive, and it tells the round-trip time.
        }

        request.Dispose();
        Assert.Equal(0, control.NumberInFlight);
        Assert.Equal(delivered ? genes : 0, GetField<int>(control, "ackCount"));
        Assert.Equal(delivered ? genes : 0, (int)GetField<uint>(control, "deliverySuccess"));
        Assert.Equal(delivered ? 0 : 1, GetField<int>(control, "silentRounds"));
    }

    [Fact]
    public void OnlyTheGenesThatWereSentAreDelivered()
    {
        var control = this.CreateControl();
        this.connection.CongestionControl = control;
        using var request = new SendTransmission(this.connection, 44);
        using (this.connection.ConnectionTerminal.LockSend.EnterScope())
        {// The send loop of the fixture has to wait, so only the two genes below are sent.
            var memory = BytePool.Default.Rent(8_000).AsMemory(0, 8_000);
            Assert.Equal(NetResult.Success, request.SendBlock(0, 0, memory, default));
            memory.Return();
            request.ProcessSingleSend(this.sender);
            request.ProcessSingleSend(this.sender);
            Assert.True(request.GeneSerialMax > 2);
            Assert.Equal(2, control.NumberInFlight);
            request.ProcessReceive_Response();
            request.Dispose();
        }

        Assert.Equal(0, control.NumberInFlight);
        Assert.Equal(2, GetField<int>(control, "ackCount"));
    }

    private static void Elapse(ICongestionControl control, IEnumerable<SendGene> genes, int mics)
    {// Moves everything that has happened into the past.
        foreach (var x in genes.Where(x => x.Node is not null))
        {
            Shift(x, "<SentMics>k__BackingField", mics);
        }

        Shift(control, "refractoryMics", mics);
        Shift(control, "brakeMics", mics);
        Shift(control, "resendMics", mics);
    }

    private static void Shift(object instance, string name, long mics)
        => SetField(instance, name, GetField<long>(instance, name) - mics);

    private static T GetField<T>(object instance, string name)
        => (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

    private static void SetField(object instance, string name, object value)
        => instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, value);

    private static void PrepareSender(NetSender sender)
        => typeof(NetSender).GetMethod("Prepare", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sender, null);

    private static void DisposeGenes(IEnumerable<SendGene> genes)
    {
        foreach (var x in genes)
        {
            x.Dispose(false);
        }
    }

    private ICongestionControl CreateControl(double window = Window, int rttMics = 5_000)
    {// Slow start with a window above the initial one. With a round trip of 5 milliseconds the timeout is 26 milliseconds, and the controller resends four genes per call.
        this.connection.AddRtt(rttMics);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "cwnd", window);
        return control;
    }

    private void StartRound(ICongestionControl control, IEnumerable<SendGene> genes, int waitMics)
    {// The genes have waited longer than the timeout: the call starts a round of timeout retransmissions and resends up to four genes, which are four failures.
        PrepareSender(this.sender);
        Elapse(control, genes, waitMics);
        control.Process(this.sender, 0, 0);
    }

    private void EndRound(ICongestionControl control)
    {// The round of HyStart++ is over, and the next update of the window, on every 11th call, evaluates it.
        SetField(control, "currentRoundMics", GetField<long>(control, "currentRoundMics") - 1_000_000);
        for (var i = 0; i < 11; i++)
        {
            control.Process(this.idleSender, 0, 0);
        }
    }

    private SendGene[] SendGenes(ICongestionControl control, int count)
    {
        this.connection.CongestionControl = control;
        var genes = new SendGene[count];
        for (var i = 0; i < count; i++)
        {
            genes[i] = new SendGene(this.transmission);
            genes[i].SetSend(PacketPool.Rent().AsMemory(0, PacketHeader.Length));
            Assert.True(genes[i].Send_NotThreadSafe(this.sender, 0));
        }

        return genes;
    }

    private NetSender CreateSender()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var logger = this.fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>().RootLogService.GetLogger<NetSender>();
        return new(terminal, terminal.NetBase, logger);
    }
}
