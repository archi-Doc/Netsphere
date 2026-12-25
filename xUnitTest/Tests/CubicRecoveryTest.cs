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
/// The loss recovery of the CUBIC controller: a reduction after a premature timeout is taken back, slow start survives an interruption,
/// and overtaken genes are not sent again. It also covers the cases of the window, the pacing, HyStart++ and the loss ratio that <see cref="FlowControlAuditTest"/> leaves open.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class CubicRecoveryTest : IDisposable
{
    private readonly NetFixture fixture;
    private readonly ClientConnection connection;
    private readonly SendTransmission transmission;
    private readonly NetSender sender;
    private readonly NetSender idleSender; // It has no capacity: a controller cannot send anything again through it, whatever time a test takes.

    public CubicRecoveryTest(NetFixture fixture)
    {
        this.fixture = fixture;
        this.connection = this.CreateConnection();
        this.transmission = new SendTransmission(this.connection, 42);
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

    [Theory]
    [InlineData(0, true)] // The round trip took exactly as long as the round had waited.
    [InlineData(600_000, true)] // A second: the delay of the path has grown far beyond the timeout.
    [InlineData(-1, false)] // A microsecond less than the wait: the acknowledgements were due before the round, so its genes were lost as far as the controller can tell.
    [InlineData(-300_000, false)] // The round-trip time that the connection had measured before.
    public void ARoundTripAsLongAsTheWaitOfTheRoundTakesTheReductionBack(int differenceMics, bool restored)
    {
        this.connection.AddRtt(100_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "cwnd", 100d);
        var genes = this.SendGenes(control, 100);

        // The timeout is 100 + 25 + 4 x 50 + 10 = 335 milliseconds. 400 milliseconds pass without an acknowledgement: every gene is sent again,
        // and the round is a loss event that reduces the window, 100 x 0.8. The threshold follows it, so slow start is about to end.
        var wait = this.Round(control, genes, 400_000);
        Assert.Equal(80d, Window(control));
        Assert.Equal(80d, Threshold(control));
        Assert.Equal(100d, LastMaximum(control));
        Assert.Equal(wait, GetField<long>(control, "undoMics"));

        // The acknowledgement of a resent gene may belong to either datagram: it is no round-trip sample, and it decides nothing.
        // Slow start ends with the next update of the window, which follows the cubic curve from now on: at most half a gene per acknowledgement.
        Assert.All(genes.Take(10), x => Assert.Null(x.Dispose(true)));
        this.CompleteInterval(control);
        Assert.False(InSlowStart(control));
        Assert.InRange(Window(control), 80d, 85d);
        Assert.Equal(wait, GetField<long>(control, "undoMics"));
        var window = Window(control);
        var epoch = GetField<long>(control, "epochStart");
        Assert.NotEqual(0L, epoch);

        // The first gene that was sent once tells how long the round trip takes.
        control.AddRtt((int)wait + differenceMics);
        Assert.Equal(0L, GetField<long>(control, "undoMics"));
        if (restored)
        {// The round started before the acknowledgements could arrive, so it says nothing about loss. Everything is as it was before the round.
            Assert.Equal(100d, Window(control));
            Assert.Equal(10_000d, Threshold(control));
            Assert.Equal(0d, LastMaximum(control));
            Assert.True(InSlowStart(control));
            Assert.Equal(0L, GetField<long>(control, "epochStart"));
        }
        else
        {
            Assert.Equal(window, Window(control));
            Assert.Equal(80d, Threshold(control));
            Assert.Equal(100d, LastMaximum(control));
            Assert.False(InSlowStart(control));
            Assert.Equal(epoch, GetField<long>(control, "epochStart"));
        }

        // Twenty more acknowledgements add a gene each in slow start: 100 + 20. On the cubic curve they add ten genes at the most.
        Assert.All(genes.Skip(10).Take(20), x => Assert.Null(x.Dispose(true)));
        this.CompleteInterval(control);
        if (restored)
        {
            Assert.Equal(120d, Window(control));
            Assert.True(InSlowStart(control));
        }
        else
        {
            Assert.InRange(Window(control), window, window + 10d);
            Assert.False(InSlowStart(control));
        }

        DisposeGenes(genes);
    }

    [Fact]
    public void AShorterRoundTripSettlesTheReductionForGood()
    {
        this.connection.AddRtt(100_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "cwnd", 100d);
        var genes = this.SendGenes(control, 100);
        var wait = this.Round(control, genes, 400_000);
        Assert.Equal(wait, GetField<long>(control, "undoMics"));

        // The first sample is shorter than the wait of the round: the acknowledgements would have arrived in time, so the genes were lost.
        control.AddRtt((int)wait - 1);
        AssertReduced();
        Assert.Equal(0L, GetField<long>(control, "undoMics"));

        // Only the first sample decides. The delay of the path may grow later, which tells nothing about that round.
        control.AddRtt((int)wait);
        control.AddRtt(int.MaxValue);
        AssertReduced();
        DisposeGenes(genes);

        void AssertReduced()
        {
            Assert.Equal(80d, Window(control));
            Assert.Equal(80d, Threshold(control));
            Assert.Equal(100d, LastMaximum(control));
        }
    }

    [Fact]
    public void ARestorationReturnsToTheStateBeforeTheReduction()
    {
        this.connection.AddRtt(100_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);

        // Slow start ended at 90 genes after a loss at a window of 120, and the window has grown to 100 since.
        SetField(control, "slowstart", false);
        SetField(control, "cwnd", 100d);
        SetField(control, "ssthresh", 90d);
        SetField(control, "lastMaxCwnd", 120d);
        var genes = this.SendGenes(control, 100);

        // The round reduces the window: 100 x 0.8. It had not regained the last maximum, so the next one is set below the window: 100 x 0.9 (fast convergence).
        // The window is in use, so a cubic epoch has started at the reduced window meanwhile.
        var wait = this.Round(control, genes, 400_000);
        Assert.Equal(80d, Window(control));
        Assert.Equal(80d, Threshold(control));
        Assert.Equal(90d, LastMaximum(control), 9);
        Assert.NotEqual(0L, GetField<long>(control, "epochStart"));

        // The values before the reduction return, not those of a new connection, and the curve starts again at the restored window.
        control.AddRtt((int)wait);
        Assert.Equal(100d, Window(control));
        Assert.Equal(90d, Threshold(control));
        Assert.Equal(120d, LastMaximum(control));
        Assert.False(InSlowStart(control));
        Assert.Equal(0L, GetField<long>(control, "epochStart"));
        Assert.Equal(0L, GetField<long>(control, "undoMics"));
        DisposeGenes(genes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // The wait of a round that is long over is not the wait of this reduction.
    public void AReductionAfterDetectedLossIsNotTakenBack(bool earlierRound)
    {
        this.connection.AddRtt(1_000_000); // The timeout is 1,000 + 250 + 4 x 500 + 10 = 3,260 milliseconds, far above the time that this test takes.
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "cwnd", 100d);
        if (earlierRound)
        {// Two genes waited for the timeout once. Two retransmissions are no loss event, (2 - 1) / 32 = 0.03, so the window was not reduced.
            var early = this.SendGenes(control, 2);
            this.Round(control, early, 4_000_000);
            Assert.All(early, x => Assert.Null(x.Dispose(true)));
            for (var i = 0; i < 10_000; i++)
            {// Ten seconds pass, in which the ratio of the lost genes halves ten times.
                control.Process(this.idleSender, 1_000, 1d);
            }

            Assert.Equal(100d, Window(control));
            Assert.NotEqual(0L, GetField<long>(control, "roundMics"));
        }

        // Thirty genes: twenty arrive, and their acknowledgements show that the other ten are missing. 1.5 seconds have passed, less than the timeout.
        var genes = this.SendGenes(control, 30);
        Assert.All(genes.Take(20), x => Assert.NotNull(x.Dispose(true)));
        var lost = genes.Skip(20).ToArray();
        Elapse(control, lost, 1_500_000);
        foreach (var x in lost)
        {
            control.LossDetected(x);
        }

        // They are sent again, one per round of the send loop. Three in a row are a loss event: (1 + 0.999 + 0.999 - 1) / 32 = 0.06, above the threshold of 0.05.
        this.ResendUntil(control, ResendCount(control) + 10);
        Assert.Equal(0, GetField<int>(control, "silentRounds"));
        Assert.Equal(0L, GetField<long>(control, "undoMics"));
        AssertReduced();

        // No timeout was involved. However long the round trip turns out to be, the genes were lost.
        control.AddRtt(int.MaxValue);
        AssertReduced();
        DisposeGenes(genes);

        void AssertReduced()
        {
            Assert.Equal(80d, Window(control));
            Assert.Equal(80d, Threshold(control));
            Assert.Equal(100d, LastMaximum(control));
            Assert.False(InSlowStart(control)); // Detected loss above the initial window ends slow start at once.
        }
    }

    [Fact]
    public void ADetectedLossAfterTheRoundKeepsBothReductions()
    {
        this.connection.AddRtt(1_000_000); // The timeout is 1,000 + 250 + 4 x 500 + 10 = 3,260 milliseconds.
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "cwnd", 100d);
        var genes = this.SendGenes(control, 100);
        var wait = this.Round(control, genes, 4_000_000);
        Assert.Equal(80d, Window(control));
        Assert.Equal(wait, GetField<long>(control, "undoMics"));

        // The path answers: twenty resent genes are acknowledged, which ends slow start at the reduced window and adds a fraction of a gene.
        Assert.All(genes.Take(20), x => Assert.Null(x.Dispose(true)));
        this.CompleteInterval(control);
        var window = Window(control);
        Assert.InRange(window, 80d, 90d);
        Assert.False(InSlowStart(control));

        // 1.5 seconds later the acknowledgements show that ten genes are missing. They are sent again, and the window is reduced for the second time.
        // This loss is real, whatever the timeout was: nothing is taken back any more, also not the reduction of the round.
        var lost = genes.Skip(20).Take(10).ToArray();
        Elapse(control, genes, 1_500_000);
        foreach (var x in lost)
        {
            control.LossDetected(x);
        }

        this.ResendUntil(control, ResendCount(control) + 10);
        Assert.Equal(0, GetField<int>(control, "silentRounds"));
        Assert.Equal(window * 0.8d, Window(control), 9);
        Assert.Equal(window * 0.8d, Threshold(control), 9);
        Assert.Equal(0L, GetField<long>(control, "undoMics"));
        var lastMaximum = LastMaximum(control);

        control.AddRtt(int.MaxValue);
        Assert.Equal(window * 0.8d, Window(control), 9);
        Assert.Equal(window * 0.8d, Threshold(control), 9);
        Assert.Equal(lastMaximum, LastMaximum(control));
        Assert.False(InSlowStart(control));
        DisposeGenes(genes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwoRoundsThatReducedTheWindowAreTakenBackTogether(bool longEnough)
    {
        this.connection.AddRtt(100_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "cwnd", 100d);
        var genes = this.SendGenes(control, 100);
        var first = this.Round(control, genes, 400_000);
        Assert.Equal(80d, Window(control));

        // A resent gene is acknowledged, and the others wait for the backed-off timeout again: the second round is another loss event, 80 x 0.8.
        // The acknowledged gene has ended slow start at the reduced window and added a fraction of a gene.
        Assert.Null(genes[0].Dispose(true));
        var second = this.Round(control, genes, 1_200_000);
        Assert.True(second > first);
        Assert.Equal(second, GetField<long>(control, "undoMics"));
        var window = Window(control);
        var threshold = Threshold(control);
        var lastMaximum = LastMaximum(control);
        Assert.InRange(window, 64d, 64.5d);
        Assert.InRange(threshold, 64d, 64.5d);
        Assert.False(InSlowStart(control));

        // A round trip between the two waits explains the first round, but not the second one.
        control.AddRtt(longEnough ? (int)second : (int)second - 1);
        Assert.Equal(0L, GetField<long>(control, "undoMics"));
        if (longEnough)
        {// Both rounds were premature: the state before the first one returns.
            Assert.Equal(100d, Window(control));
            Assert.Equal(10_000d, Threshold(control));
            Assert.Equal(0d, LastMaximum(control));
            Assert.True(InSlowStart(control));
        }
        else
        {
            Assert.Equal(window, Window(control));
            Assert.Equal(threshold, Threshold(control));
            Assert.Equal(lastMaximum, LastMaximum(control));
            Assert.False(InSlowStart(control));
        }

        DisposeGenes(genes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALaterRoundRaisesTheRoundTripThatTakesTheReductionBack(bool longEnough)
    {
        this.connection.AddRtt(100_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "cwnd", 100d);
        var genes = this.SendGenes(control, 100);
        var first = this.Round(control, genes, 400_000);
        Assert.Equal(80d, Window(control));
        Assert.Equal(first, GetField<long>(control, "undoMics"));

        // Nothing is acknowledged, and the backed-off timeout passes too. The same interruption does not reduce the window again,
        // but the reduction is now taken back only if the round trip is longer than the second round had waited as well.
        var second = this.Round(control, genes, 1_200_000);
        Assert.True(second > first);
        Assert.Equal(80d, Window(control));
        Assert.Equal(second, GetField<long>(control, "undoMics"));

        control.AddRtt(longEnough ? (int)second : (int)second - 1);
        Assert.Equal(longEnough ? 100d : 80d, Window(control));
        Assert.Equal(longEnough ? 10_000d : 80d, Threshold(control));
        Assert.Equal(longEnough ? 0d : 100d, LastMaximum(control));
        Assert.Equal(0L, GetField<long>(control, "undoMics"));
        DisposeGenes(genes);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)] // A resent gene is acknowledged between the rounds, so the second round reduces the window again.
    [InlineData(true, true)]
    public void TheLongestWaitOfTheRoundsDecides(bool acknowledgedBetween, bool longEnough)
    {
        this.connection.AddRtt(100_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "cwnd", 100d);
        var genes = this.SendGenes(control, 100);

        // The first round starts late, two seconds after the genes were sent: the send loop was busy with other connections.
        var first = this.Round(control, genes, 2_000_000);
        Assert.Equal(80d, Window(control));
        if (acknowledgedBetween)
        {
            Assert.Null(genes[0].Dispose(true));
        }

        // The second round starts after 1.2 seconds. A shorter wait does not lower the round trip that takes the reduction back.
        var second = this.Round(control, genes, 1_200_000);
        Assert.True(second < first);
        Assert.Equal(first, GetField<long>(control, "undoMics"));
        var window = Window(control);
        var threshold = Threshold(control);
        var lastMaximum = LastMaximum(control);
        Assert.InRange(window, acknowledgedBetween ? 64d : 80d, acknowledgedBetween ? 64.5d : 80d);

        control.AddRtt(longEnough ? (int)first : (int)first - 1);
        Assert.Equal(longEnough ? 100d : window, Window(control));
        Assert.Equal(longEnough ? 10_000d : threshold, Threshold(control));
        Assert.Equal(longEnough ? 0d : lastMaximum, LastMaximum(control));
        Assert.Equal(0L, GetField<long>(control, "undoMics"));
        DisposeGenes(genes);
    }

    [Fact]
    public void ARestorationDoesNotLowerAWindowThatHasGrown()
    {
        this.connection.AddRtt(100_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "cwnd", 100d);
        var genes = this.SendGenes(control, 100);
        this.Round(control, genes, 400_000);
        var wait = this.Round(control, genes, 1_200_000);
        Assert.Equal(80d, Window(control));

        // The path answers after two silent rounds: slow start goes on from the reduced window, and thirty acknowledgements of resent genes
        // raise it to 80 + 30 = 110, above the 100 genes where the first round found it.
        Assert.All(genes.Take(30), x => Assert.Null(x.Dispose(true)));
        this.CompleteInterval(control);
        Assert.Equal(110d, Window(control));
        Assert.Equal(100d, LastMaximum(control));
        Assert.Equal(wait, GetField<long>(control, "undoMics"));

        // The rounds were premature. The rest of the state returns, but the window that the path has carried meanwhile stays.
        control.AddRtt((int)wait);
        Assert.Equal(110d, Window(control));
        Assert.Equal(10_000d, Threshold(control));
        Assert.Equal(0d, LastMaximum(control));
        Assert.True(InSlowStart(control));
        Assert.Equal(0L, GetField<long>(control, "undoMics"));
        DisposeGenes(genes);
    }

    [Theory]
    [InlineData(2_500_000, true)] // The gene was sent half a second after the round: its round trip was already as long during the round.
    [InlineData(999_999, false)] // The gene was sent more than two seconds after the round: the delay of the path may have grown since.
    public void TheTimeAtWhichTheGeneWasSentTellsWhetherItBelongsToTheRound(int rttMics, bool restored)
    {
        this.connection.AddRtt(100_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "cwnd", 100d);
        var genes = this.SendGenes(control, 100);
        var wait = this.Round(control, genes, 400_000);
        Assert.Equal(80d, Window(control));
        Assert.True(rttMics > wait);

        // The acknowledgement arrives three seconds after the round started. It is not this moment that counts, but the one at which its gene was sent: three seconds less the round trip.
        Elapse(control, genes, 3_000_000);
        control.AddRtt(rttMics);
        Assert.Equal(restored ? 100d : 80d, Window(control));
        Assert.Equal(restored ? 10_000d : 80d, Threshold(control));
        Assert.Equal(restored ? 0d : 100d, LastMaximum(control));
        Assert.Equal(0L, GetField<long>(control, "undoMics"));
        DisposeGenes(genes);
    }

    [Theory]
    [InlineData(500_000, 100d, 10_000d)] // The genes of the second round were sent within two seconds after the first one: the same exchange. The state before both reductions returns.
    [InlineData(2_000_001, 80d, 80d)] // Later: the first reduction stays, and only the second one is taken back.
    public void TheTimeAtWhichTheGenesOfARoundWereSentTellsWhetherItContinuesTheExchange(int pauseMics, double expectedWindow, double expectedThreshold)
    {
        this.connection.AddRtt(100_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "cwnd", 100d);

        // Eight genes do not use a window of 100, so their acknowledgements change neither the window nor slow start.
        var genes = this.SendGenes(control, 8);
        this.Round(control, genes, 400_000);
        control.Process(this.idleSender, 0, 0);
        Assert.Equal(80d, Window(control));
        Assert.All(genes, x => Assert.Null(x.Dispose(true)));

        // Eight more genes follow after the pause. They wait for three seconds, longer than an exchange lasts: only the time at which they were sent counts.
        Elapse(control, genes, pauseMics);
        genes = this.SendGenes(control, 8);
        var wait = this.Round(control, genes, 3_000_000);
        control.Process(this.idleSender, 0, 0);
        Assert.Equal(64d, Window(control), 9);
        Assert.Equal(64d, Threshold(control), 9);
        Assert.Equal(wait, GetField<long>(control, "undoMics"));

        control.AddRtt((int)wait);
        Assert.Equal(expectedWindow, Window(control), 9);
        Assert.Equal(expectedThreshold, Threshold(control), 9);
        Assert.True(InSlowStart(control));
        DisposeGenes(genes);
    }

    [Fact]
    public void ARoundOfALaterExchangeSettlesTheReductionWithoutReducingTheWindowItself()
    {
        this.connection.AddRtt(100_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "cwnd", 100d);
        var genes = this.SendGenes(control, 8);
        this.Round(control, genes, 400_000);
        control.Process(this.idleSender, 0, 0);
        Assert.Equal(80d, Window(control));
        Assert.NotEqual(0L, GetField<long>(control, "undoMics"));
        Assert.All(genes, x => Assert.Null(x.Dispose(true)));

        // More than two seconds later a single gene is sent, and it waits for the timeout. One retransmission is no loss event, so this round keeps no state of its own.
        Elapse(control, genes, 2_000_001);
        genes = this.SendGenes(control, 1);
        this.Round(control, genes, 3_000_000);
        control.Process(this.idleSender, 0, 0);
        Assert.Equal(80d, Window(control));
        Assert.Equal(0L, GetField<long>(control, "undoMics"));

        // A long round trip explains the round of this exchange. It must not take back the reduction of the earlier one.
        control.AddRtt(int.MaxValue);
        Assert.Equal(80d, Window(control));
        Assert.Equal(80d, Threshold(control));
        Assert.Equal(100d, LastMaximum(control));
        DisposeGenes(genes);
    }

    [Theory]
    [InlineData(1_500_000, true)] // The delay of the path has grown from 100 milliseconds to 1.5 seconds, more than the second that the round had waited.
    [InlineData(150_000, false)] // The acknowledgements were due long before the round: its genes were lost.
    public void TheFirstGeneThatWasSentOnceDecidesAboutTheReduction(int roundTripMics, bool restored)
    {
        var connections = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, this.fixture.NetUnit.NetTerminal); // No thread sends the genes of this terminal.
        using var client = this.CreateConnection(connections);
        client.AddRtt(100_000);
        ICongestionControl control = new CubicCongestionControl(client);
        client.CongestionControl = control;
        SetField(control, "cwnd", 20d);
        using var block = CreateBlock(client, 30);
        var chain = GetField<SendGene.GoshujinClass>(block, "genes").GeneSerialListChain;
        var genes = Enumerable.Range(0, 30).Select(x => chain.GetOrDefault(x)!).ToArray();
        Send(20);
        Assert.Equal(20, control.NumberInFlight);

        // The timeout of 335 milliseconds passes, and the round reduces the window: 20 x 0.8.
        var wait = this.Round(control, genes, 1_000_000);
        Assert.Equal(16d, Window(control));
        Assert.Equal(16d, Threshold(control));

        // An Ack frame for the first ten genes arrives 100 milliseconds later. Each of them was sent twice, so the frame gives no round-trip sample and decides nothing.
        Elapse(control, genes, 100_000);
        block.ProcessReceive_AckBlock(block.GeneSerialMax, 10, Span<byte>.Empty, 0);
        Assert.Equal(10, control.NumberInFlight);
        Assert.Equal(wait, GetField<long>(control, "undoMics"));
        Assert.Equal(16d, Window(control));

        // Five new genes follow. The next frame acknowledges the other resent genes and, after them, the new ones: the first of those tells the round-trip time.
        Send(5);
        Elapse(control, genes, roundTripMics);
        block.ProcessReceive_AckBlock(block.GeneSerialMax, 25, Span<byte>.Empty, 0);
        Assert.Equal(0, control.NumberInFlight);
        Assert.Equal(0L, GetField<long>(control, "undoMics"));
        Assert.Equal(restored ? 20d : 16d, Window(control));
        Assert.Equal(restored ? 10_000d : 16d, Threshold(control));
        Assert.Equal(restored ? 0d : 20d, LastMaximum(control));

        void Send(int count)
        {
            for (var i = 0; i < count; i++)
            {
                Assert.Equal(ProcessSendResult.Remaining, block.ProcessSingleSend(this.sender));
            }
        }
    }

    [Theory]
    [InlineData(1, false, true, false)] // A single round: the timeout may only have been too short for a moment.
    [InlineData(2, false, true, true)] // Two rounds in a row: the path was interrupted.
    [InlineData(3, false, true, true)]
    [InlineData(2, true, true, false)] // An acknowledgement between the rounds: the path was not interrupted, it loses genes.
    [InlineData(2, false, false, false)] // Slow start had ended before: the threshold stays where the reduction has put it.
    public void SlowStartSurvivesAnInterruption(int rounds, bool acknowledgedBetween, bool slowStart, bool survives)
    {
        this.connection.AddRtt(100_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "slowstart", slowStart);
        SetField(control, "cwnd", 40d);

        // A small block: eight genes do not use a window of 40, so their acknowledgements neither raise the window nor end slow start by themselves.
        var genes = this.SendGenes(control, 8).ToList();
        for (var i = 0; i < rounds; i++)
        {
            if (i > 0 && acknowledgedBetween)
            {
                Assert.Null(genes[0].Dispose(true));
                genes.RemoveAt(0);
            }

            this.Round(control, genes, i == 0 ? 400_000 : 1_200_000);
        }

        // Every round that follows an acknowledgement is a loss event: 40 x 0.8 = 32, and 32 x 0.8 = 25.6. Rounds in a row belong to the same event.
        var window = Window(control);
        var threshold = Threshold(control);
        Assert.Equal(acknowledgedBetween ? 25.6d : 32d, window, 9);
        Assert.Equal(window, threshold);
        Assert.Equal(slowStart, InSlowStart(control));

        // The path answers. After an interruption nothing arrived, which tells nothing about the capacity: the first acknowledgement removes the threshold.
        Assert.Null(genes[0].Dispose(true));
        genes.RemoveAt(0);
        Assert.Equal(survives ? 10_000d : threshold, Threshold(control));
        Assert.Equal(0, GetField<int>(control, "silentRounds"));
        this.CompleteInterval(control);
        Assert.Equal(window, Window(control));

        // A larger block follows and uses the window, and six of the resent genes are acknowledged.
        // Slow start adds a gene for each of them. Otherwise it ends at the threshold, and the cubic curve adds half a gene per acknowledgement at the most.
        genes.AddRange(this.SendGenes(control, 24));
        control.Process(this.idleSender, 0, 0);
        Assert.All(genes.Take(6), x => Assert.Null(x.Dispose(true)));
        this.CompleteInterval(control);
        if (survives)
        {
            Assert.Equal(window + 6d, Window(control), 9);
            Assert.True(InSlowStart(control));
        }
        else
        {
            Assert.InRange(Window(control), window, window + 3d);
            Assert.False(InSlowStart(control));
        }

        DisposeGenes(genes);
    }

    [Theory]
    [InlineData(100_000, 8_000, 11_000)] // 8 + 2 + 1 milliseconds
    [InlineData(100_000, 40_000, 51_000)] // 40 + 10 + 1 milliseconds
    [InlineData(100_000, 79_200, 100_000)] // 79.2 + 19.8 + 1 milliseconds, which is the smoothed round-trip time: the wait is never longer.
    [InlineData(100_000, 300_000, 100_000)]
    [InlineData(5_000, 2_000, 3_500)] // 2 + 0.5 + 1 milliseconds. The estimate is at its lower limit, where no acknowledgement is too early, but this gene was not sent again at all.
    public void AnOvertakenGeneOpensTheReorderingWindow(int rttMics, int delayMics, int expectedMics)
    {
        this.connection.AddRtt(rttMics);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        var gene = this.SendGenes(control, 1)[0];

        // The peer has acknowledged later genes, so this one is taken for lost...
        control.LossDetected(gene);
        Assert.Equal(SendGene.State.LossDetected, gene.CurrentState);
        Assert.Equal(0, GetField<int>(control, "reorderingMics"));
        Elapse(control, [gene], delayMics);
        var lossMics = gene.LossMics;

        // ...but it is acknowledged before it is sent again: its datagram was only overtaken. From now on a detected loss waits a quarter longer than this delay, and a millisecond.
        Assert.NotNull(gene.Dispose(true));
        var after = Mics.FastSystem;
        Assert.Equal(0, this.connection.ResendCount);

        // The clock moves on during the test, so the delay that the controller has seen is known only within the time that the call took.
        Assert.InRange(GetField<int>(control, "reorderingMics"), expectedMics, Expected(after - lossMics));
        Assert.Equal(16, GetField<int>(control, "reorderingCredit"));

        int Expected(long delay)
        {
            delay = Math.Min(delay, rttMics);
            return (int)Math.Min(delay + (delay >> 2) + 1_000, rttMics);
        }
    }

    [Theory]
    [InlineData(0, 1_000)] // The acknowledgement arrives with the retransmission: no wait would have been needed, so the window is the millisecond.
    [InlineData(250_000, 313_500)] // A quarter of the round trip after the retransmission, too early for it: 250 + 62.5 + 1 milliseconds.
    [InlineData(750_000, 0)] // 0.75 of the shortest round trip: the retransmission itself may have been acknowledged.
    [InlineData(1_000_000, 0)]
    public void AnEarlyAcknowledgementOfAResentGeneShowsThatItWasOvertaken(int elapsedMics, int expectedMics)
    {
        this.connection.AddRtt(1_000_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        var gene = this.SendGenes(control, 1)[0];

        // The gene was sent 1.5 seconds ago, more than a round trip, when its loss is detected: it is sent again at once (the timeout is 1,000 + 250 + 4 x 500 + 10 = 3,260 milliseconds).
        Elapse(control, [gene], 1_500_000);
        control.LossDetected(gene);
        this.Resend(control);
        Assert.Equal(1, this.connection.ResendCount);
        Assert.Equal(SendGene.State.Resent, gene.CurrentState);
        Assert.Equal(0, GetField<int>(control, "reorderingMics"));

        Elapse(control, [gene], elapsedMics);
        var lossMics = gene.LossMics;
        Assert.Null(gene.Dispose(true));
        var after = Mics.FastSystem;
        if (expectedMics == 0)
        {
            Assert.Equal(0, GetField<int>(control, "reorderingMics"));
            Assert.Equal(0, GetField<int>(control, "reorderingCredit"));
        }
        else
        {// The delay counts from the detection of the loss.
            Assert.InRange(GetField<int>(control, "reorderingMics"), expectedMics, Expected(after - lossMics));
            Assert.Equal(16, GetField<int>(control, "reorderingCredit"));
        }

        static int Expected(long delay)
        {
            delay = Math.Min(delay, 1_000_000);
            return (int)Math.Min(delay + (delay >> 2) + 1_000, 1_000_000);
        }
    }

    [Fact]
    public void ADetectedLossWaitsForTheReorderingWindow()
    {
        // The timeout is 1,000 + 250 + 4 x 500 + 10 = 3,260 milliseconds, and the genes were sent 1.1 seconds ago: more than a round trip, so they may be sent again.
        this.connection.AddRtt(1_000_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        var genes = this.SendGenes(control, 3);
        Elapse(control, genes, 1_100_000);

        // No gene was overtaken so far: a detected loss is sent again at once.
        control.LossDetected(genes[0]);
        this.Resend(control);
        Assert.Equal(1, this.connection.ResendCount);

        // The second gene is acknowledged 700 milliseconds after its loss was detected: on this path datagrams overtake each other by that time.
        control.LossDetected(genes[1]);
        Elapse(control, genes, 700_000);
        Assert.NotNull(genes[1].Dispose(true));
        var wait = GetField<int>(control, "reorderingMics");
        Assert.InRange(wait, 876_000, 1_000_000); // 700 + 175 + 1 milliseconds, and what the clock has added.

        // The third gene waits that long after the detection of its loss before it is sent again.
        control.LossDetected(genes[2]);
        this.Resend(control);
        Assert.Equal(1, this.connection.ResendCount);
        Elapse(control, genes, 100_000);
        this.Resend(control);
        Assert.Equal(1, this.connection.ResendCount);
        Assert.Equal(SendGene.State.LossDetected, genes[2].CurrentState);

        // The next Ack frame reports the same loss once more. The wait still counts from the first report.
        control.LossDetected(genes[2]);
        Elapse(control, genes, wait - 100_000);
        this.Resend(control);
        Assert.Equal(2, this.connection.ResendCount);
        Assert.Equal(SendGene.State.Resent, genes[2].CurrentState);
        DisposeGenes(genes);
    }

    [Fact]
    public void AGeneThatCannotBeSentAgainYetDoesNotHoldUpTheLossQueue()
    {
        // Ten genes per second: the controller sends a single gene again per call. The timeout is 3,260 milliseconds.
        this.connection.AddRtt(1_000_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        var genes = this.SendGenes(control, 2);
        Elapse(control, [genes[1]], 1_500_000);

        // The first gene was sent a moment ago, less than a round trip, so it cannot be sent again yet. It goes to the end of the queue and leaves the capacity to the second one.
        control.LossDetected(genes[0]);
        control.LossDetected(genes[1]);
        this.Resend(control);
        Assert.Equal(1, this.connection.ResendCount);
        Assert.Equal(SendGene.State.LossDetected, genes[0].CurrentState);
        Assert.Equal(SendGene.State.Resent, genes[1].CurrentState);
        Assert.Same(genes[0], Assert.Single(GetField<Queue<SendGene>>(control, "genesLossDetected")));

        // Its turn comes after a round trip, before the timeout.
        Elapse(control, [genes[0]], 1_500_000);
        this.Resend(control);
        Assert.Equal(2, this.connection.ResendCount);
        Assert.Equal(SendGene.State.Resent, genes[0].CurrentState);
        Assert.Equal(0, GetField<int>(control, "silentRounds"));
        Assert.Empty(GetField<Queue<SendGene>>(control, "genesLossDetected"));
        DisposeGenes(genes);
    }

    [Fact]
    public void AGeneThatTheTimeoutHasSentAgainLeavesTheLossQueue()
    {
        this.connection.AddRtt(1_000_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "reorderingMics", 1_000_000); // The datagrams overtake each other on this path.
        SetField(control, "reorderingCredit", 16);
        var genes = this.SendGenes(control, 1);

        // The loss is detected 3.2 seconds after the gene was sent. The timeout of 3,260 milliseconds passes before the wait of a second is over.
        Elapse(control, genes, 3_200_000);
        control.LossDetected(genes[0]);
        Elapse(control, genes, 100_000);
        this.Resend(control);
        Assert.Equal(1, this.connection.ResendCount);
        Assert.Equal(1, GetField<int>(control, "silentRounds"));

        // The entry in the queue is stale now: the gene is not sent once more when the wait is over.
        Elapse(control, genes, 1_100_000);
        this.Resend(control);
        Assert.Equal(1, this.connection.ResendCount);
        Assert.Empty(GetField<Queue<SendGene>>(control, "genesLossDetected"));
        DisposeGenes(genes);
    }

    [Fact]
    public void TheReorderingWindowEndsWellBeforeTheTimeout()
    {
        // Three equal samples: the variation falls from 500 to 375 and 281.25 milliseconds, and the timeout is 1,000 + 250 + 4 x 281.25 + 10 = 2,385 milliseconds.
        for (var i = 0; i < 3; i++)
        {
            this.connection.AddRtt(1_000_000);
        }

        Assert.Equal(2_385_000, this.connection.RetransmissionTimeout);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        var genes = this.SendGenes(control, 2);
        Elapse(control, genes, 300_000);

        // A gene was overtaken by 900 milliseconds. 900 + 225 + 1 is more than the smoothed round-trip time, which is the limit of the window.
        control.LossDetected(genes[0]);
        Elapse(control, genes, 900_000);
        Assert.NotNull(genes[0].Dispose(true));
        Assert.Equal(1_000_000, GetField<int>(control, "reorderingMics"));

        // A detected loss does not wait for the whole window, but for half of the time between the round trip and the timeout: (2,385 - 1,000) / 2 = 692.5 milliseconds.
        // Otherwise the timeout would pass first and start a round of retransmissions. The gene was sent 1.2 seconds ago here, more than a round trip.
        control.LossDetected(genes[1]);
        this.Resend(control);
        Assert.Equal(0, this.connection.ResendCount);
        Elapse(control, genes, 360_000);
        this.Resend(control);
        Assert.Equal(0, this.connection.ResendCount);
        Elapse(control, genes, 332_500);
        this.Resend(control);
        Assert.Equal(1, this.connection.ResendCount);
        Assert.Equal(0, GetField<int>(control, "silentRounds")); // It was not the timeout that sent it again.
        DisposeGenes(genes);
    }

    [Fact]
    public void TheReorderingWindowShrinksWhileTheGenesAreReallyLost()
    {
        this.connection.AddRtt(100_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        var genes = this.SendGenes(control, 2);

        // A gene was overtaken by 150 milliseconds: the window is the smoothed round-trip time, 100 milliseconds.
        control.LossDetected(genes[0]);
        Elapse(control, genes, 150_000);
        Assert.NotNull(genes[0].Dispose(true));
        var expected = 100_000;
        Assert.Equal(expected, GetField<int>(control, "reorderingMics"));

        for (var i = 1; i <= 112; i++)
        {// The other gene is reported as lost again and again, and it never arrives before it is sent again: the wait was for nothing.
            control.LossDetected(genes[1]);
            Elapse(control, genes, 150_000);
            this.Resend(control);
            Assert.Equal(i, this.connection.ResendCount);
            if (i % 16 == 0)
            {// Every 16 genes that were sent again halve the window: 50, 25, 12.5, 6.25, 3.125 and 1.562 milliseconds. Below a millisecond it ends.
                expected >>= 1;
                if (expected < 1_000)
                {
                    expected = 0;
                }
            }

            Assert.Equal(expected, GetField<int>(control, "reorderingMics"));
        }

        Assert.Equal(0, expected);
        DisposeGenes(genes);
    }

    [Fact]
    public void AnotherOvertakenGeneRenewsTheReorderingWindowAndNeverShortensIt()
    {
        // A round trip of a second: the window may be as long as that, and the timeout is 3,260 milliseconds.
        this.connection.AddRtt(1_000_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        var genes = this.SendGenes(control, 4);

        // Overtaken by 400 milliseconds: 400 + 100 + 1, and what the clock has added.
        Overtake(genes[0], 400_000);
        var wait = GetField<int>(control, "reorderingMics");
        Assert.InRange(wait, 501_000, 1_000_000);

        // Fifteen genes that were really lost leave the window as it is: the sixteenth would halve it.
        Lose(15);
        Assert.Equal(wait, GetField<int>(control, "reorderingMics"));
        Assert.Equal(1, GetField<int>(control, "reorderingCredit"));

        // Another gene is overtaken, by 8 milliseconds only. The window covers the longest delay that was seen, so it stays,
        // and the count of the lost genes starts again: fifteen more do not halve it either.
        Overtake(genes[1], 8_000);
        Assert.Equal(wait, GetField<int>(control, "reorderingMics"));
        Assert.Equal(16, GetField<int>(control, "reorderingCredit"));
        Lose(15);
        Assert.Equal(wait, GetField<int>(control, "reorderingMics"));

        // A gene that was overtaken by more extends the window, up to the smoothed round-trip time: 900 + 225 + 1 is more than that.
        Overtake(genes[2], 900_000);
        Assert.True(wait < 1_000_000);
        Assert.Equal(1_000_000, GetField<int>(control, "reorderingMics"));
        DisposeGenes(genes);

        void Overtake(SendGene gene, int delayMics)
        {// The loss of the gene is detected, and it is acknowledged this time later, before it is sent again.
            control.LossDetected(gene);
            Elapse(control, [gene], delayMics);
            Assert.NotNull(gene.Dispose(true));
        }

        void Lose(int count)
        {// The last gene is reported as lost and sent again 1.5 seconds later: more than a round trip, and longer than any window.
            var resent = this.connection.ResendCount;
            for (var i = 0; i < count; i++)
            {
                control.LossDetected(genes[3]);
                Elapse(control, [genes[3]], 1_500_000);
                this.Resend(control);
            }

            Assert.Equal(resent + count, this.connection.ResendCount);
        }
    }

    [Fact]
    public void AGeneThatWaitedForTheTimeoutIsNotTakenForAnOvertakenOne()
    {
        this.connection.AddRtt(1_000_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        var gene = this.SendGenes(control, 1)[0];

        // The loss of the gene is detected 1.5 seconds after it was sent, and it is sent again.
        Elapse(control, [gene], 1_500_000);
        control.LossDetected(gene);
        this.Resend(control);
        Assert.Equal(1, this.connection.ResendCount);
        Assert.Equal(0, GetField<int>(control, "silentRounds"));

        // No acknowledgement arrives, and after the timeout of 3,260 milliseconds the gene is sent for the third time.
        Elapse(control, [gene], 4_000_000);
        this.Resend(control);
        Assert.Equal(2, this.connection.ResendCount);
        Assert.Equal(1, GetField<int>(control, "silentRounds"));

        // An acknowledgement that arrives right after that shows that the timeout was too short. It says nothing about datagrams that overtake each other.
        Assert.Null(gene.Dispose(true));
        Assert.Equal(0, GetField<int>(control, "reorderingMics"));
        Assert.Equal(0, GetField<int>(control, "reorderingCredit"));
    }

    [Fact]
    public void AnOvertakenGeneDoesNotMakeTheBackoffStrict()
    {
        this.connection.AddRtt(1_000_000); // Earlier than 750 milliseconds after a retransmission is too early for it, and the timeout is 3,260 milliseconds.
        ICongestionControl control = new CubicCongestionControl(this.connection);
        var genes = this.SendGenes(control, 2);
        Elapse(control, genes, 1_500_000);

        // The loss of the first gene is detected, and it is sent again. Its acknowledgement arrives at once: the first datagram was overtaken.
        // That is too early for the retransmission, but it does not show that the timeout is too short, which only a gene sent once could disprove.
        control.LossDetected(genes[0]);
        this.Resend(control);
        Assert.Equal(1, this.connection.ResendCount);
        Assert.Null(genes[0].Dispose(true));
        Assert.NotEqual(0, GetField<int>(control, "reorderingMics"));

        // The other gene waits for the timeout and is sent again, which doubles the interval.
        Elapse(control, genes, 4_000_000);
        this.Resend(control);
        Assert.Equal(2, this.connection.ResendCount);
        Assert.Equal(2, this.connection.Taichi);

        // It is acknowledged a round trip later. The acknowledgement of a resent gene still ends the backoff.
        Elapse(control, genes, 1_000_000);
        Assert.Null(genes[1].Dispose(true));
        Assert.Equal(1, this.connection.Taichi);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // A gene is acknowledged between the rounds: the path answers, so the second round is the first one of another silence.
    public void OnlyARoundThatFollowsASilentRoundRestartsTheCubicEpoch(bool acknowledgedBetween)
    {
        this.connection.AddRtt(100_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "slowstart", false);

        // Nine genes use the window of ten (7/8), and seven acknowledgements start a cubic epoch. Two genes stay in flight.
        var genes = this.SendGenes(control, 9).ToList();
        control.Process(this.idleSender, 0, 0);
        for (var i = 0; i < 7; i++)
        {
            Assert.NotNull(genes[0].Dispose(true));
            genes.RemoveAt(0);
        }

        this.CompleteInterval(control);
        var window = Window(control);
        Assert.NotEqual(0L, GetField<long>(control, "epochStart"));

        // The first round of timeout retransmissions leaves the epoch alone: the timeout may only have been too short.
        Elapse(control, genes, 400_000);
        var epoch = GetField<long>(control, "epochStart");
        this.Resend(control);
        Assert.Equal(1, GetField<int>(control, "silentRounds"));
        Assert.Equal(epoch, GetField<long>(control, "epochStart"));
        this.Resend(control);
        Assert.Equal(2, this.connection.ResendCount);
        if (acknowledgedBetween)
        {
            Assert.Null(genes[0].Dispose(true));
            genes.RemoveAt(0);
        }

        // The second round starts 1.2 seconds later. If nothing was acknowledged since the first one, the path is interrupted,
        // and the time until it answers again does not belong to the epoch.
        Elapse(control, genes, 1_200_000);
        epoch = GetField<long>(control, "epochStart");
        Assert.NotEqual(0L, epoch);
        this.Resend(control);
        Assert.Equal(acknowledgedBetween ? 1 : 2, GetField<int>(control, "silentRounds"));
        Assert.Equal(acknowledgedBetween ? epoch : 0L, GetField<long>(control, "epochStart"));

        // Two or three retransmissions are no loss event, so it was not a reduction of the window that ended the epoch.
        Assert.Equal(window, Window(control));
        Assert.True(GetField<bool>(control, "acknowledged"));
        DisposeGenes(genes);
    }

    [Fact]
    public void TheWindowDoesNotJumpAfterALongInterruption()
    {
        this.connection.AddRtt(100_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "slowstart", false);
        SetField(control, "cwnd", 40d);
        SetField(control, "ssthresh", 40d);
        var genes = this.SendGenes(control, 40);

        // The path is interrupted for more than five seconds: the timeout and four backed-off intervals pass without an acknowledgement.
        this.Round(control, genes, 400_000);
        for (var i = 0; i < 4; i++)
        {
            this.Round(control, genes, 1_200_000);
        }

        // The interruption is a single loss event: 40 x 0.8.
        Assert.Equal(32d, Window(control));
        Assert.Equal(40d, LastMaximum(control));

        // The path answers again: sixteen genes are acknowledged, and others take their place, so that the window stays in use.
        for (var i = 0; i < 16; i++)
        {
            Assert.Null(genes[i].Dispose(true));
            genes[i] = this.SendGenes(control, 1)[0];
        }

        this.CompleteInterval(control);

        // The cubic curve starts when the path answers: it is at 33 genes then, which gives (33 - 32) / 32 genes per acknowledgement, 32.5 in all.
        // If the five seconds of silence belonged to the epoch, the curve would be far above the last maximum of 40, and the window would grow by a third of a gene or more per acknowledgement.
        Assert.InRange(Window(control), 32d, 34d);
        DisposeGenes(genes);
    }

    [Fact]
    public void ASteadyFlowOfAFewGenesDoesNotOpenTheWindow()
    {
        this.connection.AddRtt(100_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        var genes = new Queue<SendGene>(this.SendGenes(control, 20));
        for (var i = 0; i < 1_100; i++)
        {// A gene per millisecond: the oldest one is acknowledged, and a new one follows it.
            control.Process(this.idleSender, 1_000, 1d);
            Assert.NotNull(genes.Dequeue().Dispose(true));
            genes.Enqueue(this.SendGenes(control, 1)[0]);
        }

        // Slow start adds a gene per acknowledgement only while half of the window is in flight, and twenty genes are half of a window of 40.
        // The last update before that adds the acknowledgements of one interval, eleven at the most: 10 + 10 + 11 + 11 = 42 here, and never more than 51.
        // If the flow counted as a use of the window, it would have grown by all 1,100 acknowledgements.
        Assert.Equal(20, control.NumberInFlight);
        Assert.InRange(Window(control), 41d, 51d);
        Assert.True(InSlowStart(control));
        DisposeGenes(genes);
    }

    [Theory]
    [InlineData(8, false)] // Half of the window is enough in slow start, but not after it.
    [InlineData(13, false)] // 13 x 8 = 104, less than 16 x 7 = 112.
    [InlineData(14, true)] // 14 x 8 = 112
    [InlineData(16, true)]
    public void AfterSlowStartTheWindowGrowsOnlyWhileSevenEighthsOfItAreInUse(int inFlight, bool grows)
    {
        this.connection.AddRtt(100_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "slowstart", false);
        SetField(control, "cwnd", 16d);
        SetField(control, "ssthresh", 16d);
        var genes = this.SendGenes(control, inFlight);
        control.Process(this.idleSender, 0, 0);
        Assert.Equal(grows, GetField<bool>(control, "capacityLimited"));

        // Eight acknowledgements add 0.05 genes each, the least while no loss has set a maximum: 16 + 8 x 0.05.
        Assert.All(genes.Take(8), x => Assert.NotNull(x.Dispose(true)));
        this.CompleteInterval(control);
        Assert.Equal(grows ? 16.4d : 16d, Window(control), 9);
        DisposeGenes(genes);
    }

    [Theory]
    [InlineData(100_000, 40d, 0, 1_000, 1d)] // 0.4 genes per millisecond. A transfer whose window happens to be empty a millisecond after it sent is still paced: one gene.
    [InlineData(20_000, 40d, 0, 1_000, 3d)] // 2 genes per millisecond: the burst of a round, 1.5 times that.
    [InlineData(100_000, 40d, 0, 10_000, 4d)] // The pacing would have sent 10 x 0.4 genes since the last one.
    [InlineData(100_000, 40d, 0, 100_000, 10d)] // After a round trip the whole window of 40 genes would have been sent, but at most the initial window leaves at once.
    [InlineData(100_000, 4d, 0, 1_000_000, 4d)] // Never more than the window.
    [InlineData(100_000, 40d, 1, 100_000, 2d)] // A gene is in flight: the pause does not count, and one more gene is available, as with any gene in flight.
    public void WithNothingInFlightTheUnusedPacingBudgetIsAvailableAtOnce(int rttMics, double window, int inFlight, int pauseMics, double expected)
    {
        this.connection.AddRtt(rttMics);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "cwnd", window);
        this.CompleteInterval(control);

        // The pacing rate is the window per round trip, in genes per millisecond.
        var regen = window / rttMics * 1_000d;
        Assert.Equal(regen, GetField<double>(control, "regen"), 9);
        Assert.Equal(expected, Budget(pauseMics), 9);

        // The last gene that was sent is acknowledged, and the pause passes.
        var genes = this.SendGenes(control, inFlight + 1).ToList();
        Assert.NotNull(genes[inFlight].Dispose(true));
        Assert.Equal(inFlight, control.NumberInFlight);
        Elapse(control, genes, pauseMics);
        var sentMics = GetField<long>(control, "sentMics");
        control.Process(this.idleSender, 0, 0);
        var after = Mics.FastSystem;

        // The clock moves on during the test, so the pause that the controller has seen is known only within the time that the call took.
        var capacity = GetField<double>(control, "capacity");
        Assert.InRange(capacity, expected, Budget(after - sentMics));
        Assert.Equal((int)capacity, GetField<int>(control, "capacityInt"));

        // That many genes leave before the controller is congested.
        var sent = 0;
        while (!control.IsCongested && sent < 100)
        {
            genes.AddRange(this.SendGenes(control, 1));
            sent++;
        }

        Assert.Equal((int)capacity - inFlight, sent);
        DisposeGenes(genes);

        double Budget(long pause)
        {
            var burst = Math.Max(regen * 1.5d, 1d);
            if (inFlight > 0)
            {
                return Math.Min(window, inFlight + burst);
            }

            return Math.Min(window, Math.Max(burst, Math.Min(pause * regen / 1_000d, 10d)));
        }
    }

    [Fact]
    public void ARisingRoundTripTimeCountsOnlyFromAWindowOfSixteenGenes()
    {
        this.connection.AddRtt(5_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "cwnd", 15d);
        var genes = this.SendGenes(control, 15);
        this.HystartRound(control, genes, 10_000, 0);
        Assert.Equal(10_000, GetField<int>(control, "previousMinRtt"));

        // The shortest round trip is 20 milliseconds longer, far more than the tolerance of 4 milliseconds.
        // A window of 15 genes is too small to tell a queue from jitter: slow start goes on with a gene per acknowledgement, 15 + 8.
        this.HystartRound(control, genes, 30_000, 8);
        Assert.Equal(0, GetField<int>(control, "cssRounds"));
        Assert.Equal(23d, Window(control));
        Assert.Equal(30_000, GetField<int>(control, "previousMinRtt"));

        // The window has passed 16 genes now, and the next increase starts conservative slow start: 23 + 8 / 4.
        this.HystartRound(control, genes, 50_000, 8);
        Assert.Equal(2, GetField<int>(control, "cssRounds")); // The round of the increase is the first one.
        Assert.Equal(50_000, GetField<int>(control, "cssBaselineMinRtt"));
        Assert.Equal(25d, Window(control));
        Assert.True(InSlowStart(control));
        DisposeGenes(genes);
    }

    [Theory]
    [InlineData(80_000, 89_000, false)] // An eighth of the round-trip time is 10 to 11 milliseconds: 9 more are within the tolerance,
    [InlineData(80_000, 92_000, true)] // and 12 more are not.
    [InlineData(200_000, 215_999, false)] // An eighth would be 25 milliseconds, but the tolerance is 16 milliseconds at the most.
    [InlineData(200_000, 216_000, true)]
    public void TheToleranceForARisingRoundTripTimeIsAnEighthOfItUpToSixteenMilliseconds(int previousMics, int currentMics, bool conservative)
    {
        this.connection.AddRtt(previousMics);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "cwnd", 16d);
        var genes = this.SendGenes(control, 16);
        this.HystartRound(control, genes, previousMics, 0);
        Assert.Equal(previousMics, GetField<int>(control, "previousMinRtt"));

        // Conservative slow start adds a quarter of a gene per acknowledgement: 16 + 8 / 4. Slow start adds a gene: 16 + 8.
        this.HystartRound(control, genes, currentMics, 8);
        Assert.Equal(conservative ? 2 : 0, GetField<int>(control, "cssRounds"));
        Assert.Equal(conservative ? 18d : 24d, Window(control));
        Assert.True(InSlowStart(control));
        DisposeGenes(genes);
    }

    [Theory]
    [InlineData(false)] // The window reaches the threshold.
    [InlineData(true)] // A loss is detected.
    public void TheRoundsOfConservativeSlowStartEndWithSlowStart(bool loss)
    {
        this.connection.AddRtt(100_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "cwnd", 20d);
        SetField(control, "ssthresh", 21d);
        SetField(control, "cssRounds", 3);
        var genes = this.SendGenes(control, 20);
        control.Process(this.idleSender, 0, 0);
        if (loss)
        {
            SetField(control, "negativeFactor", 60d);
            control.Process(this.idleSender, 0, 0);
            Assert.Equal(16d, Window(control));
        }
        else
        {// 20 + 8 / 4 is above the threshold of 21.
            Assert.All(genes.Take(8), x => Assert.NotNull(x.Dispose(true)));
            this.CompleteInterval(control);
        }

        // A slow start that is resumed later must not begin in the fourth round.
        Assert.False(InSlowStart(control));
        Assert.Equal(0, GetField<int>(control, "cssRounds"));
        DisposeGenes(genes);
    }

    [Theory]
    [InlineData(10d, 30d, true, 8d, 30d, true)] // Slow start with the initial window: the threshold of 30 genes stays, and slow start goes on to it from the reduced window.
    [InlineData(9d, 9d, true, 7.2d, 9d, true)] // The second reduction in a row below the initial window keeps the threshold of the first one.
    [InlineData(10.5d, 30d, true, 8.4d, 8.4d, false)] // Above the initial window a detected loss ends slow start at once, at the reduced window.
    [InlineData(10d, 30d, false, 8d, 8d, false)] // After slow start the threshold follows the window, whatever its size.
    public void AReductionOfTheInitialWindowKeepsTheThresholdOfSlowStart(double window, double threshold, bool slowStart, double expectedWindow, double expectedThreshold, bool expectedSlowStart)
    {
        this.connection.AddRtt(100_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "slowstart", slowStart);
        SetField(control, "cwnd", window);
        SetField(control, "ssthresh", threshold);

        // Sixty genes in a row were lost. Most genes are lost, so the lower limit of the window is two genes: window x 0.8.
        SetField(control, "negativeFactor", 60d);
        control.Process(this.idleSender, 0, 0);
        Assert.Equal(expectedWindow, Window(control), 9);
        Assert.Equal(expectedThreshold, Threshold(control), 9);
        Assert.Equal(expectedSlowStart, InSlowStart(control));
        Assert.False(GetField<bool>(control, "acknowledged"));
    }

    [Fact]
    public void TheReportedFailureRatioIsNeverNegative()
    {
        var control = new CubicCongestionControl(this.connection);
        Assert.Equal(0d, control.FailureRatio); // Nothing has been sent.

        // The first failure does not count, because a single loss says nothing.
        SetField(control, "positiveFactor", 19d);
        Assert.Equal(0d, control.FailureRatio);
        SetField(control, "negativeFactor", 1d);
        Assert.Equal(0d, control.FailureRatio);
        SetField(control, "negativeFactor", 6d);
        Assert.Equal(0.2d, control.FailureRatio, 9);
    }

    [Theory]
    [InlineData(1, true)] // Successive rounds of the send loop: (1 + 0.999 + 0.999 - 1) / 32 = 0.062
    [InlineData(100, true)] // (1 + 0.933 + 0.871 - 1) / 32 = 0.056
    [InlineData(500, false)] // Spread over a whole round trip: (1 + 0.707 + 0.5 - 1) / 32 = 0.038
    [InlineData(1_000, false)] // (1 + 0.5 + 0.25 - 1) / 32 = 0.023
    public void ThreeLossesReduceTheWindowOnlyWhenTheyAreCloseTogether(int spacing, bool reduced)
    {
        this.connection.AddRtt(1_000_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "cwnd", 20d); // Above the lower limit for a lossy path.

        // The genes were sent 1.5 seconds ago: more than a round trip, so a detected loss is sent again at once, and less than the timeout of 3,260 milliseconds.
        var genes = this.SendGenes(control, 3);
        Elapse(control, genes, 1_500_000);
        for (var i = 0; i < 3; i++)
        {// The send loop calls the controller once per millisecond, and the count of the lost genes halves once per round trip: by 0.5 ^ (1 / 1000) per call.
            for (var j = 1; i > 0 && j < spacing; j++)
            {
                control.Process(this.idleSender, 1_000, 1d);
            }

            control.LossDetected(genes[i]);
            PrepareSender(this.sender);
            control.Process(this.sender, 1_000, 1d);
            Assert.Equal(i + 1, this.connection.ResendCount);
        }

        // The next call counts the last one. Without a queue on the path the ratio is taken over at least 32 genes, and the threshold is 0.05.
        control.Process(this.idleSender, 1_000, 1d);
        Assert.Equal(reduced ? 16d : 20d, Window(control));
        Assert.Equal(reduced ? 16d : 10_000d, Threshold(control));
        DisposeGenes(genes);
    }

    [Theory]
    [InlineData(980_000, 385_000, false)] // 85 milliseconds above the shortest round trip, which is a quarter of it and the ack delay of 10 milliseconds: not a queue yet.
    [InlineData(980_008, 385_001, true)] // A microsecond more.
    public void TwoLossesInTheInitialWindowReduceItOnlyWhenTheRoundTripTimeShowsAQueue(int sampleMics, int smoothedMics, bool queue)
    {
        // The estimate is 7/8 x 300 + 1/8 x 980 = 385 milliseconds, and the shortest round trip is 300 milliseconds. The timeout is 385 + 96 + 4 x 261 + 10 = 1,536 milliseconds.
        this.connection.AddRtt(300_000);
        this.connection.AddRtt(sampleMics);
        Assert.Equal(smoothedMics, this.connection.SmoothedRtt);
        Assert.Equal(300_000, this.connection.MinimumRtt);
        ICongestionControl control = new CubicCongestionControl(this.connection);

        // Eight of ten genes arrive, and the loss of the other two is detected 500 milliseconds after they were sent.
        var genes = this.SendGenes(control, 10);
        Assert.All(genes.Take(8), x => Assert.NotNull(x.Dispose(true)));
        var lost = genes.Skip(8).ToArray();
        Elapse(control, lost, 500_000);
        foreach (var x in lost)
        {
            control.LossDetected(x);
        }

        this.ResendUntil(control, 2);
        control.Process(this.idleSender, 0, 0);

        // Without a queue the ratio is taken over at least 32 genes: (2 - 1) / 32 = 0.03, below the threshold of 0.05.
        // With a queue the ten genes count as they are: (2 - 1) / 10 = 0.1. The window is the initial one, so slow start goes on from 10 x 0.8.
        Assert.Equal(queue ? 8d : 10d, Window(control));
        Assert.Equal(10_000d, Threshold(control));
        Assert.True(InSlowStart(control));
        DisposeGenes(genes);
    }

    private static void Elapse(ICongestionControl control, IEnumerable<SendGene> genes, long mics)
    {// Lets time pass: everything that has happened so far moves into the past.
        foreach (var x in genes.Where(x => x.Node is not null))
        {
            SetField(x, "<SentMics>k__BackingField", x.SentMics - mics);
            if (x.LossMics != 0)
            {// 0: no loss of the gene was detected.
                x.LossMics -= mics;
            }
        }

        Shift("refractoryMics");
        Shift("brakeMics");
        Shift("resendMics");
        Shift("sentMics");
        if (GetField<long>(control, "epochStart") != 0)
        {// 0: no cubic epoch is in progress.
            Shift("epochStart");
        }

        void Shift(string name)
            => SetField(control, name, GetField<long>(control, name) - mics);
    }

    private static double Window(ICongestionControl control)
        => GetField<double>(control, "cwnd");

    private static double Threshold(ICongestionControl control)
        => GetField<double>(control, "ssthresh");

    private static double LastMaximum(ICongestionControl control)
        => GetField<double>(control, "lastMaxCwnd");

    private static bool InSlowStart(ICongestionControl control)
        => GetField<bool>(control, "slowstart");

    private static int ResendCount(ICongestionControl control)
        => ((CubicCongestionControl)control).Connection.ResendCount;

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

    private static SendTransmission CreateBlock(ClientConnection connection, int genes)
    {// A block of this number of genes. None of them is sent yet.
        var length = FirstGeneFrame.MaxGeneLength + ((genes - 2) * FollowingGeneFrame.MaxGeneLength) + 1;
        var transmission = new SendTransmission(connection, 43);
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
        return transmission;
    }

    private void Resend(ICongestionControl control)
    {// A round of the send loop in which the sender has capacity, so that the controller can send genes again.
        PrepareSender(this.sender);
        control.Process(this.sender, 0, 0);
    }

    private void ResendUntil(ICongestionControl control, int resendCount)
    {// The controller sends a few genes again per call.
        for (var i = 0; i < 1_000 && ResendCount(control) < resendCount; i++)
        {
            this.Resend(control);
        }

        Assert.Equal(resendCount, ResendCount(control));
    }

    private long StartRound(ICongestionControl control, IReadOnlyCollection<SendGene> genes, long waitMics)
    {// The genes in flight wait this long without an acknowledgement: a round of timeout retransmissions starts and sends the oldest one again.
        // Returns the wait of the round as the controller has stored it.
        var rounds = GetField<int>(control, "silentRounds");
        Elapse(control, genes, waitMics);
        var sentMics = genes.Where(x => x.Node is not null).Min(x => x.SentMics);
        PrepareSender(this.sender);
        var before = Mics.FastSystem;
        control.Process(this.sender, 0, 0);
        var after = Mics.FastSystem;
        Assert.Equal(rounds + 1, GetField<int>(control, "silentRounds"));

        // The wait of the oldest gene. The clock moves on during the test, so it is known only within the time that the call took.
        var wait = GetField<long>(control, "roundMics");
        Assert.InRange(wait, before - sentMics, after - sentMics);
        Assert.InRange(wait, waitMics, long.MaxValue);
        return wait;
    }

    private long Round(ICongestionControl control, IReadOnlyCollection<SendGene> genes, long waitMics)
    {// A whole round: it continues until every gene that was sent before it has been sent again. Returns its wait.
        var resendCount = ResendCount(control) + control.NumberInFlight;
        var wait = this.StartRound(control, genes, waitMics);
        this.ResendUntil(control, resendCount);
        return wait;
    }

    private void CompleteInterval(ICongestionControl control)
    {// The window is updated on every 11th call. Nothing is sent again through the idle sender.
        do
        {
            control.Process(this.idleSender, 0, 0);
        }
        while (GetField<int>(control, "cubicCount") != 0);
    }

    private void HystartRound(ICongestionControl control, SendGene[] genes, int rttMics, int acknowledged)
    {// A round trip of slow start with eight samples, the number that a round needs to count.
        for (var i = 0; i < acknowledged; i++)
        {// Another gene takes the place of the acknowledged one, so that the window stays in use.
            Assert.NotNull(genes[i].Dispose(true));
            genes[i] = this.SendGenes(control, 1)[0];
        }

        control.AddRtt(rttMics + 50_000); // The shortest one counts.
        for (var i = 1; i < 8; i++)
        {
            control.AddRtt(rttMics);
        }

        // The round is over, and the next update of the window evaluates it.
        SetField(control, "currentRoundMics", GetField<long>(control, "currentRoundMics") - 10_000_000);
        this.CompleteInterval(control);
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

    private ClientConnection CreateConnection(ConnectionTerminal? connections = null)
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var connection = new ClientConnection(terminal.PacketTerminal, connections ?? terminal.ConnectionTerminal, 12345, Alternative.NetNode, new(0, new IPEndPoint(IPAddress.Loopback, 12345)));
        connection.Initialize(new ConnectionAgreement(), new byte[Connection.EmbryoSize]);
        return connection;
    }

    private NetSender CreateSender()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var logger = this.fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>().RootLogService.GetLogger<NetSender>();
        return new(terminal, terminal.NetBase, logger);
    }
}
