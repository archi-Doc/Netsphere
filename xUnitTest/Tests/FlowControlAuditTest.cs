// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections;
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

[Collection(NetFixtureCollection.Name)]
public class FlowControlAuditTest : IDisposable
{
    private readonly NetFixture fixture;
    private readonly ClientConnection connection;
    private readonly SendTransmission transmission;
    private readonly NetSender sender;
    private readonly NetSender idleSender; // It has no capacity: a controller cannot resend through it, whatever time a test takes.

    public FlowControlAuditTest(NetFixture fixture)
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

    [Fact]
    public void AnIdleControllerIsNotCongested()
    {// The boost rate is 0.15 genes per millisecond here, below one gene per round.
        this.connection.AddRtt(100_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        for (var i = 0; i < 300; i++)
        {
            control.Process(this.idleSender, 1_000, 1d);
            if (i >= 20)
            {
                Assert.False(control.IsCongested);
            }
        }

        // The idle time is credited for a burst, and it is not a use of the window.
        Assert.Equal(66_666, GetField<long>(control, "boostMicsMax"));
        Assert.Equal(66_666, GetField<long>(control, "boostMics"));
        Assert.False(GetField<bool>(control, "capacityLimited"));

        // The genes after the first one are still paced: 1 / 0.15 = 7 rounds for the next one.
        var genes = this.SendGenes(control, 1);
        Assert.True(control.IsCongested);
        control.Process(this.idleSender, 1_000, 1d);
        Assert.True(control.IsCongested);
        var rounds = 1;
        while (control.IsCongested && rounds < 100)
        {
            control.Process(this.idleSender, 1_000, 1d);
            rounds++;
        }

        Assert.InRange(rounds, 6, 8);
        DisposeGenes(genes);
    }

    [Fact]
    public void ANewControllerSendsTheFirstGeneAtOnce()
    {
        this.connection.AddRtt(300_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        Assert.False(control.IsCongested);
        for (var i = 0; i < 200; i++)
        {
            control.Process(this.idleSender, 1_000, 1d);
            Assert.False(control.IsCongested);
        }

        // A single gene, not a burst.
        var genes = this.SendGenes(control, 1).ToList();
        Assert.True(control.IsCongested);
        control.Process(this.idleSender, 1_000, 1d);
        Assert.True(control.IsCongested);

        // The window still limits the genes in flight, however long the sender waits.
        genes.AddRange(this.SendGenes(control, 9));
        Assert.Equal(10, control.NumberInFlight);
        for (var i = 0; i < 1_000; i++)
        {
            control.Process(this.idleSender, 1_000, 1d);
            Assert.True(control.IsCongested);
        }

        Assert.Equal(10, GetField<int>(control, "capacityInt"));
        DisposeGenes(genes);
    }

    [Fact]
    public void TheCubicEpochExcludesIdleTime()
    {
        this.connection.AddRtt(5_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        for (var i = 0; i < 11; i++)
        {// Completes an interval of the window update, so that the following ones start below.
            control.Process(this.idleSender, 1_000, 1d);
        }

        // The window was reduced from 100 to 80 one second before the connection became idle for 60 seconds.
        SetField(control, "slowstart", false);
        SetField(control, "cwnd", 80d);
        SetField(control, "ssthresh", 80d);
        SetField(control, "lastMaxCwnd", 100d);
        SetField(control, "originPoint", 100d);
        SetField(control, "tcpCwnd", 80d);
        SetField(control, "k", (ulong)CubicCongestionControl.CubicRoot(((1ul << 40) / 410) * 20));
        SetField(control, "epochStart", Mics.FastSystem - 61_000_000);
        for (var i = 0; i < 66; i++)
        {
            control.Process(this.idleSender, 909_091, 909.091d);
        }

        var genes = this.SendGenes(control, 80);
        control.Process(this.idleSender, 1_000, 1d); // The window is in use.
        Assert.All(genes.Take(40), x => Assert.NotNull(x.Dispose(true)));
        for (var i = 0; i < 10; i++)
        {
            control.Process(this.idleSender, 1_000, 1d);
        }

        // One second after the reduction the curve is at 92, below the last maximum. With the idle time it would be far above it,
        // and the window would grow by half a gene per acknowledgement.
        Assert.InRange(GetField<double>(control, "increasePerAck"), 0.1d, 0.25d);
        Assert.InRange(GetField<double>(control, "cwnd"), 84d, 90d);
        DisposeGenes(genes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReleasedNodeIsUsedAgain(bool cubic)
    {
        this.connection.AddRtt(5_000);
        ICongestionControl control = cubic ? new CubicCongestionControl(this.connection) : new NoCongestionControl();
        var first = this.SendGenes(control, 1)[0];
        var node = first.Node;
        Assert.NotNull(node);
        first.Dispose(true);
        Assert.Null(first.Node);

        // A node that waits for its next use does not keep the gene and its transmission alive.
        Assert.Null(cubic ? ((UnorderedLinkedList<SendGene>.Node)node).Value : ((OrderedMultiMap<long, SendGene>.Node)node).Value);

        var second = this.SendGenes(control, 1)[0];
        Assert.Same(node, second.Node);
        Assert.Equal(1, control.NumberInFlight);

        control.RemoveInFlight(second, false);
        for (var i = 0; i < 16; i++)
        {
            control.AddInFlight(second, 0);
            control.RemoveInFlight(second, false);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1_000; i++)
        {
            control.AddInFlight(second, 0);
            control.RemoveInFlight(second, false);
        }

        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Assert.True(allocated < 16_000, $"Registering a gene 1,000 times allocated {allocated} bytes.");
        Assert.Equal(0, control.NumberInFlight);
        second.Dispose(false);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ANodeReleasedByAFailedResendIsUsedAgain(bool cubic, bool lossDetected)
    {
        this.connection.AddRtt(5_000);
        ICongestionControl control = cubic ? new CubicCongestionControl(this.connection) : new NoCongestionControl();
        var other = new SendTransmission(this.connection, 43);
        var gene = this.SendGenes(control, 1, other)[0];
        var node = gene.Node;
        Assert.NotNull(node);
        if (lossDetected)
        {
            control.LossDetected(gene);
        }

        // The transmission has ended, but its gene is still in flight.
        other.Dispose();
        Elapse(control, [gene]);
        control.Process(this.sender, 0, 0);
        Assert.Null(gene.Node);
        Assert.Equal(0, control.NumberInFlight);
        Assert.Equal(0, this.connection.ResendCount);

        var next = this.SendGenes(control, 1)[0];
        Assert.Same(node, next.Node);
        Assert.Equal(1, control.NumberInFlight);
        DisposeGenes([gene, next]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheNumberOfRetainedNodesIsLimited(bool cubic)
    {
        this.connection.AddRtt(5_000);
        ICongestionControl control = cubic ? new CubicCongestionControl(this.connection) : new NoCongestionControl();
        var genes = this.SendGenes(control, 1_100);
        Assert.Equal(1_100, control.NumberInFlight);
        Assert.Empty(GetField<ICollection>(control, "freeNodes"));
        DisposeGenes(genes);
        Assert.Equal(0, control.NumberInFlight);
        Assert.Equal(1_024, GetField<ICollection>(control, "freeNodes").Count);
    }

    [Fact]
    public void TheWindowGrowsInSlowStartOnlyWhileItIsInUse()
    {
        this.connection.AddRtt(5_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        var genes = this.SendGenes(control, 10);
        Process(10);
        Assert.All(genes, x => Assert.NotNull(x.Dispose(true)));
        Process(1);
        Assert.Equal(20d, GetField<double>(control, "cwnd"));
        Assert.True(GetField<bool>(control, "slowstart"));

        // A single gene does not use the window: its acknowledgement is not a reason to grow.
        genes = this.SendGenes(control, 1);
        Process(1);
        Assert.NotNull(genes[0].Dispose(true));
        Process(10);
        Assert.Equal(20d, GetField<double>(control, "cwnd"));
        Assert.Equal(0, GetField<int>(control, "ackCount"));

        // Six genes fill the capacity.
        Assert.Equal(6, GetField<int>(control, "capacityInt"));
        genes = this.SendGenes(control, 6);
        Process(1);
        Assert.All(genes, x => Assert.NotNull(x.Dispose(true)));
        Process(10);
        Assert.Equal(26d, GetField<double>(control, "cwnd"));

        void Process(int count)
        {
            for (var i = 0; i < count; i++)
            {
                control.Process(this.idleSender, 1_000, 1d);
            }
        }
    }

    [Fact]
    public void EveryLossEventReducesTheWindowOnceDownToTheMinimum()
    {
        this.connection.AddRtt(5_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        var genes = this.SendGenes(control, 4).ToList();

        Assert.Equal(1, LoseEverything());
        Assert.Equal(8d, GetField<double>(control, "cwnd"));
        Assert.Equal(8d, GetField<double>(control, "ssthresh"));
        Assert.Equal(10d, GetField<double>(control, "lastMaxCwnd"));

        // The window had not regained the last maximum: the next one is set below the window (fast convergence).
        // The window itself has already grown a little by the acknowledgement, so the reduced value is read from the threshold.
        Acknowledge();
        Assert.Equal(1, LoseEverything());
        Assert.Equal(6.4d, GetField<double>(control, "ssthresh"), 9);
        Assert.Equal(7.2d, GetField<double>(control, "lastMaxCwnd"), 9);
        Assert.InRange(GetField<double>(control, "cwnd"), 6.4d, 7.41d);

        for (var i = 0; i < 20; i++)
        {
            SetField(control, "acknowledged", true); // Stands for an acknowledgement between two loss events, without the growth that it allows.
            Assert.Equal(1, LoseEverything());
        }

        Assert.Equal(2d, GetField<double>(control, "ssthresh"));
        Assert.Equal(2d, GetField<double>(control, "cwnd"));
        DisposeGenes(genes);

        void Acknowledge()
        {// An acknowledgement separates two loss events. Another gene takes the place of the acknowledged one.
            genes[0].Dispose(true);
            genes.RemoveAt(0);
            genes.AddRange(this.SendGenes(control, 1));
        }

        int LoseEverything()
        {// Returns the number of reductions.
            PrepareSender(this.sender);
            Elapse(control, genes);
            var reductions = 0;
            for (var i = 0; i < 6; i++)
            {// A small window resends a single gene per round, and the ratio exceeds the threshold with the second one.
                var acknowledged = GetField<bool>(control, "acknowledged");
                var window = GetField<double>(control, "cwnd");
                control.Process(this.sender, 0, 0);
                if (acknowledged && !GetField<bool>(control, "acknowledged"))
                {
                    reductions++;
                    Assert.Equal(Math.Max(2d, window * 0.8d), GetField<double>(control, "ssthresh"), 9);
                }

                Assert.True(GetField<double>(control, "cwnd") >= 2d);
            }

            return reductions;
        }
    }

    [Fact]
    public void TheCapacityGrowsAtThePacingRate()
    {// One gene per millisecond, and 1.5 genes while the credit for a burst lasts.
        this.connection.AddRtt(10_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        var genes = this.SendGenes(control, 10).ToList();
        for (var i = 1; i <= 12; i++)
        {
            control.Process(this.idleSender, 1_000, 1d);
            Assert.Equal(Math.Min(i + 1, 10), GetField<int>(control, "capacityInt"));
            Assert.True(control.IsCongested);
        }

        // An unused capacity is cut to the genes in flight and a burst of one round.
        for (var i = 0; i < 5; i++)
        {
            Assert.NotNull(genes[i].Dispose(true));
        }

        control.Process(this.idleSender, 1_000, 1d);
        Assert.Equal(6.5d, GetField<double>(control, "capacity"));
        Assert.Equal(6, GetField<int>(control, "capacityInt"));
        Assert.False(control.IsCongested);

        genes.AddRange(this.SendGenes(control, 1));
        Assert.True(control.IsCongested);
        var credit = GetField<long>(control, "boostMics");
        control.Process(this.idleSender, 1_000, 1d);
        Assert.Equal(8d, GetField<double>(control, "capacity"));
        Assert.Equal(credit - 1_000, GetField<long>(control, "boostMics"));
        DisposeGenes(genes);
    }

    [Fact]
    public void TheSendLoopSharesTheSenderAndParksCongestedConnections()
    {
        const int Connections = 6;
        const int Genes = 20;
        var connections = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, this.fixture.NetUnit.NetTerminal);
        var clients = new ClientConnection[Connections];
        var transmissions = new SendTransmission[Connections];
        try
        {
            for (var i = 0; i < Connections; i++)
            {
                clients[i] = this.CreateConnection(connections);
                clients[i].AddRtt(1_000_000); // Nothing is resent in the first part of this test, even if it is interrupted for a while.
                transmissions[i] = clients[i].TryCreateSendTransmission()!;
                Assert.NotNull(transmissions[i]);
                var block = new byte[FirstGeneFrame.MaxGeneLength + ((Genes - 1) * FollowingGeneFrame.MaxGeneLength)];
                Assert.Equal(NetResult.Success, transmissions[i].SendBlock(0, 0, BytePool.RentedMemory.CreateFrom(block), null));
                Assert.Equal(Genes, transmissions[i].GeneSerialMax);
                Assert.IsType<CubicCongestionControl>(clients[i].CongestionControl);
            }

            Assert.Equal(Connections, connections.SendList.Count);

            // A new controller lets a single gene through.
            Round();
            Assert.All(clients, x => Assert.Equal(1, x.SendCount));
            Assert.Equal(Connections, this.sender.SendCount);
            Assert.Equal(Connections, connections.CongestedList.Count);

            // The window of each connection allows nine more genes, but the sender has a limit per round. The connections take turns.
            Round();
            Assert.Equal(NetConstants.SendCapacityPerRound, this.sender.SendCount);
            Assert.Equal(Connections + NetConstants.SendCapacityPerRound, clients.Sum(x => x.SendCount));
            Assert.InRange(clients.Max(x => x.SendCount) - clients.Min(x => x.SendCount), 0, 1);
            Assert.Equal(Connections, connections.SendList.Count);
            Assert.Empty(connections.CongestedList);

            Round();
            Assert.All(clients, x => Assert.Equal(10, x.SendCount));
            Assert.All(clients, x => Assert.Equal(10, x.CongestionControl!.NumberInFlight));
            Assert.Equal(4, this.sender.SendCount);
            Assert.Equal(Connections, connections.CongestedList.Count);

            // Time alone does not open the window.
            Round();
            Assert.All(clients, x => Assert.Equal(10, x.SendCount));
            Assert.Equal(0, this.sender.SendCount);
            Assert.Equal(Connections, connections.CongestedList.Count);

            // An acknowledgement does: one gene at once, and the others at the pacing rate.
            Acknowledge(5);
            Round();
            Assert.All(clients, x => Assert.Equal(11, x.SendCount));
            Assert.All(clients, x => Assert.Equal(6, x.CongestionControl!.NumberInFlight));
            Assert.Equal(Connections, connections.CongestedList.Count);
            Round();
            Assert.All(clients, x => Assert.Equal(15, x.SendCount));
            Assert.All(clients, x => Assert.Equal(10, x.CongestionControl!.NumberInFlight));
            Assert.Equal(Connections, connections.CongestedList.Count);

            for (var i = 0; i < 100 && clients.Any(x => x.SendCount < Genes); i++)
            {
                Acknowledge();
                Round();
            }

            Assert.All(clients, x => Assert.Equal(Genes, x.SendCount));
            Assert.All(clients, x => Assert.Null(x.SendNode!.List)); // The node is kept for the next transmission.
            Assert.Empty(connections.SendList);
            Assert.Empty(connections.CongestedList);
            Acknowledge();
            Assert.All(transmissions, x => Assert.True(x.IsDisposed));
            Assert.All(clients, x => Assert.Equal(0, x.CongestionControl!.NumberInFlight));
        }
        finally
        {
            foreach (var x in transmissions)
            {
                x?.Dispose();
            }

            foreach (var x in clients)
            {
                x?.Dispose();
            }
        }

        void Round()
        {// Two seconds pass between two rounds, enough to fill any capacity.
            PrepareSender(this.sender);
            SetField(connections, "lastCongestionControlMics", Mics.FastSystem - 2_000_000);
            connections.ProcessSend(this.sender);
            Assert.InRange(this.sender.SendCount, 0, NetConstants.SendCapacityPerRound);
            foreach (var x in clients)
            {
                if (x.SendNode is not { List: not null } node)
                {// Nothing is left to send.
                    Assert.Equal(Genes, x.SendCount);
                }
                else if (ReferenceEquals(node.List, connections.CongestedList))
                {
                    Assert.True(x.CongestionControl!.IsCongested);
                }
                else
                {// The connection keeps its turn for the next round.
                    Assert.Same(connections.SendList, node.List);
                    Assert.False(this.sender.CanSend);
                }
            }
        }

        void Acknowledge(int count = 0)
        {
            for (var i = 0; i < Connections; i++)
            {
                transmissions[i].ProcessReceive_AckBlock(Genes, count == 0 ? clients[i].SendCount : count, Span<byte>.Empty, 0);
            }
        }
    }

    [Fact]
    public void TheRoundTripTimeEstimatorFollowsTheSamples()
    {
        Assert.Equal(100_000, this.connection.SmoothedRtt);
        Assert.Equal(100_000, this.connection.MinimumRtt);
        Assert.Equal(0, this.connection.RttVar);
        Assert.Equal(135_000, this.connection.RetransmissionTimeout);

        // The first sample replaces the default.
        this.connection.AddRtt(40_000);
        Assert.Equal(40_000, this.connection.SmoothedRtt);
        Assert.Equal(20_000, this.connection.RttVar);
        Assert.Equal(40_000, this.connection.MinimumRtt);
        Assert.Equal(40_000, this.connection.LatestRtt);
        Assert.Equal(140_000, this.connection.RetransmissionTimeout);

        // 7/8 + 1/8 for the round-trip time, 3/4 + 1/4 for its variation.
        this.connection.AddRtt(80_000);
        Assert.Equal(45_000, this.connection.SmoothedRtt);
        Assert.Equal(23_750, this.connection.RttVar);
        Assert.Equal(40_000, this.connection.MinimumRtt);
        Assert.Equal(80_000, this.connection.LatestRtt);
        Assert.Equal(161_250, this.connection.RetransmissionTimeout);

        // The samples are limited to 5 milliseconds and 1 second.
        this.connection.AddRtt(1);
        Assert.Equal(5_000, this.connection.LatestRtt);
        Assert.Equal(5_000, this.connection.MinimumRtt);
        Assert.Equal(40_000, this.connection.SmoothedRtt);
        this.connection.AddRtt(int.MaxValue);
        Assert.Equal(1_000_000, this.connection.LatestRtt);
        Assert.Equal(160_000, this.connection.SmoothedRtt);
        Assert.Equal(5_000, this.connection.MinimumRtt);

        for (var i = 0; i < 200; i++)
        {
            this.connection.AddRtt(5_000);
            Assert.True(this.connection.SmoothedRtt >= 5_000);
        }

        Assert.Equal(5_000, this.connection.SmoothedRtt);
        Assert.Equal(5_000, this.connection.MinimumRtt);
    }

    [Fact]
    public void RepeatedLossNeverClosesTheWindow()
    {
        this.connection.AddRtt(5_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        var genes = this.SendGenes(control, 4);
        for (var round = 1; round <= 10; round++)
        {
            PrepareSender(this.sender);
            SetField(control, "acknowledged", true); // Stands for an acknowledgement between two loss events.
            Elapse(control, genes);
            for (var i = 0; i < 6; i++)
            {// A small window resends a single gene per round, and the ratio exceeds the threshold with the second one.
                control.Process(this.sender, 0, 0);
            }

            // 8, 6.4, 5.12, 4.096, 3.2768, 2.62144, 2.097152, 2, 2, 2
            var window = GetField<double>(control, "cwnd");
            Assert.Equal(Math.Max(2d, 10d * Math.Pow(0.8d, round)), window, 6);
            Assert.Equal(window, GetField<double>(control, "ssthresh"));
        }

        Assert.Equal(2d, GetField<double>(control, "cwnd"));

        // A window of two genes still lets the next gene through.
        control.Process(this.idleSender, 10_000, 10d);
        Assert.True(control.IsCongested);
        for (var i = 0; i < 3; i++)
        {
            genes[i].Dispose(true);
        }

        Assert.False(control.IsCongested);
        DisposeGenes(genes);
    }

    [Fact]
    public void TheWindowDoublesInSlowStartAndRecoversGraduallyAfterALoss()
    {
        this.connection.AddRtt(5_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);

        // Two genes per millisecond: one round-trip time fills the window.
        var genes = this.SendGenes(control, 10);
        control.Process(this.idleSender, 5_000, 5d);
        Assert.Equal(10d, GetField<double>(control, "capacity"));
        Assert.Equal(GetField<long>(control, "boostMicsMax"), GetField<long>(control, "boostMics"));

        // Slow start: one gene per acknowledgement.
        Assert.All(genes, x => Assert.NotNull(x.Dispose(true)));
        Process(this.idleSender, 10);
        Assert.Equal(20d, GetField<double>(control, "cwnd"));
        Assert.True(GetField<bool>(control, "slowstart"));

        var lost = this.SendGenes(control, 4);
        PrepareSender(this.sender);
        Elapse(control, lost);
        Process(this.sender, 1);
        Assert.Equal(4, this.connection.ResendCount);
        Process(this.sender, 1);
        Assert.Equal(16d, GetField<double>(control, "cwnd"));
        Assert.Equal(16d, GetField<double>(control, "ssthresh"));

        // Ten acknowledgements again, but the window follows the cubic curve towards the last maximum: 20 - 0.4 * (2.2 s)^3 = 17.
        Assert.All(lost, x => Assert.Null(x.Dispose(true)));
        genes = this.SendGenes(control, 6);
        Process(this.idleSender, 1);
        Assert.All(genes, x => Assert.NotNull(x.Dispose(true)));
        for (var i = 0; i < 11 && GetField<double>(control, "cwnd") == 16d; i++)
        {
            Process(this.idleSender, 1);
        }

        Assert.False(GetField<bool>(control, "slowstart"));
        Assert.InRange(GetField<double>(control, "cwnd"), 16.01d, 17.99d);

        void Process(NetSender netSender, int count)
        {
            for (var i = 0; i < count; i++)
            {
                control.Process(netSender, 0, 0);
            }
        }
    }

    [Fact]
    public void TheWindowDoesNotExceedItsUpperLimit()
    {
        this.connection.AddRtt(5_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "slowstart", false);
        SetField(control, "cwnd", 9_999.9d);
        SetField(control, "ssthresh", 5_000d);
        var genes = this.SendGenes(control, 10);
        control.Process(this.idleSender, 0, 0);
        Assert.All(genes, x => Assert.NotNull(x.Dispose(true)));
        for (var i = 0; i < 10; i++)
        {
            control.Process(this.idleSender, 0, 0);
        }

        Assert.Equal(0.05d, GetField<double>(control, "increasePerAck"));
        Assert.Equal(10_000d, GetField<double>(control, "cwnd"));
    }

    [Fact]
    public void SlowStartEndsWhenTheRoundTripTimeRises()
    {
        this.connection.AddRtt(5_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "cwnd", 16d);
        var genes = this.SendGenes(control, 16);

        // The first round has nothing to compare with.
        Round(10_000, 8);
        Assert.True(GetField<bool>(control, "slowstart"));
        Assert.Equal(10_000, GetField<int>(control, "previousMinRtt"));

        // 3 milliseconds more are within the tolerance of 4 milliseconds.
        Round(13_000, 8);
        Assert.True(GetField<bool>(control, "slowstart"));
        Assert.Equal(13_000, GetField<int>(control, "previousMinRtt"));

        // A round with a few samples neither ends the slow start nor becomes the reference.
        Round(60_000, 7);
        Assert.True(GetField<bool>(control, "slowstart"));
        Assert.Equal(13_000, GetField<int>(control, "previousMinRtt"));

        // The queue of the path is filling: the shortest round trip has become 4 milliseconds longer.
        Round(17_000, 8);
        Assert.False(GetField<bool>(control, "slowstart"));
        Assert.Equal(16d, GetField<double>(control, "cwnd"));
        DisposeGenes(genes);

        void Round(int rttMics, int samples)
        {
            control.AddRtt(rttMics + 50_000); // The shortest one counts.
            for (var i = 1; i < samples; i++)
            {
                control.AddRtt(rttMics);
            }

            // The round is over, and the next update of the window, on every 11th call, evaluates it.
            SetField(control, "currentRoundMics", GetField<long>(control, "currentRoundMics") - 1_000_000);
            for (var i = 0; i < 11; i++)
            {
                control.Process(this.idleSender, 0, 0);
            }
        }
    }

    [Theory]
    [InlineData(5, 1, false)] // (1 - 1) / 4.5: a single loss does not count.
    [InlineData(40, 2, false)] // (2 - 1) / 35.1 = 0.029
    [InlineData(16, 2, true)] // (2 - 1) / 14.2 = 0.070
    [InlineData(20, 4, true)] // (4 - 1) / 17.9 = 0.17
    public void OnlyRepeatedLossReducesTheWindow(int total, int lost, bool reduced)
    {
        this.connection.AddRtt(5_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "cwnd", 20d); // Above the lower limit for a lossy path.
        var genes = this.SendGenes(control, total);
        Assert.All(genes.Take(total - lost), x => Assert.NotNull(x.Dispose(true)));
        var lostGenes = genes.Skip(total - lost).ToArray();
        foreach (var x in lostGenes)
        {
            control.LossDetected(x);
        }

        // The peer reports the loss before the retransmission timeout.
        PrepareSender(this.sender);
        Elapse(control, lostGenes, this.connection.MinimumRtt * 2);
        control.Process(this.sender, 0, 0);
        Assert.Equal(lost, this.connection.ResendCount);
        control.Process(this.sender, 0, 0);
        Assert.Equal(reduced ? 16d : 20d, GetField<double>(control, "cwnd"));
        DisposeGenes(genes);
    }

    [Theory]
    [InlineData(100, 80, 20, false, 80)] // Every loss event reduces a large window.
    [InlineData(12, 80, 20, false, 10)] // Without a queue on the path, enough genes stay in flight to detect the next loss.
    [InlineData(10, 80, 20, false, 10)]
    [InlineData(5, 80, 20, false, 5)] // A loss does not raise the window.
    [InlineData(12, 80, 20, true, 9.6)] // The path is congested: the round-trip time grows before the queue overflows.
    [InlineData(2.1, 80, 20, true, 2)]
    [InlineData(12, 40, 60, false, 9.6)] // Most genes are lost: the path is interrupted, or its rate is very low.
    [InlineData(2.1, 0, 60, false, 2)]
    public void ALossyPathKeepsTheInitialWindow(double window, double delivered, double lost, bool queue, double expected)
    {
        this.connection.AddRtt(50_000);
        for (var i = 0; i < 20; i++)
        {// The acknowledgements wait up to 10 milliseconds even without a queue.
            this.connection.AddRtt(queue ? 100_000 : 60_000);
        }

        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "cwnd", window);
        SetField(control, "positiveFactor", delivered);
        SetField(control, "negativeFactor", lost);
        control.Process(this.idleSender, 0, 0);
        Assert.Equal(expected, GetField<double>(control, "cwnd"), 9);
        Assert.Equal(expected, GetField<double>(control, "ssthresh"), 9);

        // The next loss before an acknowledgement belongs to the same event.
        SetField(control, "refractoryMics", 0L);
        SetField(control, "negativeFactor", 100d);
        control.Process(this.idleSender, 0, 0);
        Assert.Equal(expected, GetField<double>(control, "cwnd"), 9);
    }

    [Theory]
    [InlineData(false, 5)] // Three acknowledgements
    [InlineData(true, 3.51)] // The path is congested: at most half a gene per acknowledgement, as before.
    public void AWindowBelowTheInitialOneRecoversQuickly(bool queue, double expected)
    {
        this.connection.AddRtt(50_000);
        for (var i = 0; i < 20; i++)
        {
            this.connection.AddRtt(queue ? 100_000 : 60_000);
        }

        ICongestionControl control = new CubicCongestionControl(this.connection);
        SetField(control, "slowstart", false);
        SetField(control, "cwnd", 2d);
        SetField(control, "ssthresh", 2d);
        SetField(control, "lastMaxCwnd", 2d);
        for (var round = 0; round < 6; round++)
        {
            var genes = this.SendGenes(control, 3);
            SetField(control, "capacityLimited", true);
            foreach (var x in genes)
            {// The acknowledgements arrive as fast as the connection has measured before.
                SetField(x, "<SentMics>k__BackingField", Mics.FastSystem - this.connection.SmoothedRtt);
                x.Dispose(true);
            }

            for (var i = 0; i < 11; i++)
            {
                control.Process(this.idleSender, 0, 0);
            }

            if (round == 0)
            {
                Assert.InRange(GetField<double>(control, "cwnd"), 2d, expected);
                Assert.Equal(!queue, GetField<double>(control, "cwnd") == expected);
            }
        }

        if (!queue)
        {// The quick recovery ends at the initial window. The cubic growth takes over from there.
            Assert.InRange(GetField<double>(control, "cwnd"), 10d, 13d);
        }
    }

    [Fact]
    public void TheWindowLimitsTheGenesInFlight()
    {
        var connections = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, this.fixture.NetUnit.NetTerminal);
        using var client = this.CreateConnection(connections);
        using var transmission = client.TryCreateSendTransmission();
        Assert.NotNull(transmission);
        Assert.Equal(NetResult.Success, transmission.SendBlock(0, 0, BytePool.RentedMemory.CreateFrom(new byte[100_000]), null));
        Assert.Equal(NetTransmissionMode.Block, transmission.Mode);
        ICongestionControl control = Assert.IsType<CubicCongestionControl>(client.CongestionControl);

        // A new controller lets a single gene through.
        Assert.Equal(1, Send());
        Assert.Equal(1, client.SendCount);

        // 0.1 genes per millisecond: the capacity reaches the window of 10 genes.
        control.Process(this.idleSender, 200_000, 200d);
        Assert.Equal(9, Send());
        Assert.Equal(10, control.NumberInFlight);

        // Time alone does not open the window.
        control.Process(this.idleSender, 200_000, 200d);
        Assert.Equal(0, Send());
        Assert.Equal(10, client.SendCount);

        // An acknowledgement does: one gene at once, and the others at the pacing rate.
        transmission.ProcessReceive_AckBlock(transmission.GeneSerialMax, 5, Span<byte>.Empty, 0);
        Assert.Equal(5, control.NumberInFlight);
        control.Process(this.idleSender, 200_000, 200d);
        Assert.Equal(1, Send());
        control.Process(this.idleSender, 200_000, 200d);
        Assert.Equal(4, Send());
        Assert.Equal(10, control.NumberInFlight);
        Assert.Equal(15, client.SendCount);
        Assert.Equal(0, client.ResendCount);

        int Send()
        {// Sends until the connection is congested, and returns the number of genes.
            var count = client.SendCount;
            for (var i = 0; i < 100; i++)
            {
                var result = client.ProcessSingleSend(this.idleSender);
                if (result != ProcessSendResult.Remaining)
                {
                    Assert.Equal(ProcessSendResult.Congested, result);
                    Assert.True(control.IsCongested);
                    break;
                }
            }

            return client.SendCount - count;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AClosedConnectionStopsRetransmitting(bool cubic)
    {
        this.connection.AddRtt(5_000);
        ICongestionControl control = cubic ? new CubicCongestionControl(this.connection) : new NoCongestionControl();
        var genes = this.SendGenes(control, 3);
        if (cubic)
        {
            control.LossDetected(genes[0]);
        }

        var sendCount = this.sender.SendCount;
        this.connection.ChangeStateInternal(Connection.State.Closed);
        Elapse(control, genes);
        for (var i = 0; i < 2; i++)
        {// The genes are dropped instead of being resent, and the next round finds nothing.
            control.Process(this.sender, 0, 0);
            Assert.Equal(0, control.NumberInFlight);
            Assert.All(genes, x => Assert.Null(x.Node));
            Assert.Equal(0, this.connection.ResendCount);
            Assert.Equal(sendCount, this.sender.SendCount);
        }

        DisposeGenes(genes);
    }

    private static void Elapse(ICongestionControl control, IEnumerable<SendGene> genes, int mics = 10_000_000)
    {// Moves everything that has happened into the past.
        foreach (var x in genes.Where(x => x.Node is not null))
        {
            Shift(x, "<SentMics>k__BackingField");
            if (x.Node is OrderedMultiMap<long, SendGene>.Node node)
            {
                GetField<OrderedMultiMap<long, SendGene>>(control, "genesInFlight").SetNodeKey(node, node.Key - mics);
            }
        }

        if (control is CubicCongestionControl)
        {
            Shift(control, "refractoryMics");
            Shift(control, "brakeMics");
            Shift(control, "resendMics");
        }

        void Shift(object instance, string name)
            => SetField(instance, name, GetField<long>(instance, name) - mics);
    }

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

    private SendGene[] SendGenes(ICongestionControl control, int count, SendTransmission? transmission = null)
    {
        this.connection.CongestionControl = control;
        var genes = new SendGene[count];
        for (var i = 0; i < count; i++)
        {
            genes[i] = new SendGene(transmission ?? this.transmission);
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
