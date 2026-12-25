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
/// Recovery from loss in the transport: when the backoff of the retransmission interval ends, a lost response that a repeated request brings back,
/// the round-trip time of the opposite side of a connection and the hint in the first gene, the attempts of a packet request,
/// and the retransmission timeout after the acknowledgement of a resent gene.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class TransportRecoveryTest : IDisposable
{
    // The connections of the backoff tests have measured a single round trip of 800 ms: MinimumRtt = SmoothedRtt = 800 ms, and RttVar is half of it.
    // RetransmissionTimeout = SmoothedRtt + SmoothedRtt / 4 + 4 x RttVar + 10 ms (ack delay) = 800 + 200 + 1_600 + 10 = 2_610 ms.
    // An acknowledgement is too early for the last datagram of a gene before 0.75 x MinimumRtt = 600 ms. The clock of a gene is moved, so no test waits this long,
    // and a test that is interrupted for less than 600 ms between two statements sees the same.
    private const int RoundTripMics = 800_000;
    private const int TimeoutMics = 2_610_000;
    private const uint RequestId = 7;

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);

    private static long lastDataId = 0x5452_5265_636F_7600;

    private readonly NetFixture fixture;
    private readonly ConnectionTerminal connections; // No thread processes it: nothing is sent, resent or cleaned unless the test does it.
    private readonly PacketTerminal packets; // The priority frames of the connections, such as an instant acknowledgement, stay in its queue.
    private readonly NetSender sender; // Not started: it only queues the datagrams.
    private readonly Queue<NetSender.Item> datagrams; // What the sender has queued for the IPv4 endpoint of the connections.
    private readonly List<Connection> opened = [];
    private readonly List<SendGene> sent = [];

    public TransportRecoveryTest(NetFixture fixture)
    {
        this.fixture = fixture;
        var unit = fixture.NetUnit;
        var logs = unit.ServiceProvider.GetRequiredService<LogUnit>().RootLogService;
        this.connections = new(unit.ServiceProvider, unit.NetTerminal);
        this.packets = new(unit.NetBase, unit.NetTerminal, logs.GetLogger<PacketTerminal>());
        this.sender = new(unit.NetTerminal, unit.NetBase, logs.GetLogger<NetSender>());
        PrepareSender(this.sender);
        this.datagrams = GetField<Queue<NetSender.Item>>(this.sender, "itemsIpv4");
    }

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        foreach (var x in this.sent)
        {
            x.Dispose(false);
        }

        foreach (var x in this.opened)
        {
            x.CloseAllTransmission();
        }

        this.sender.Stop();
        this.packets.Stop();
    }

    #region Backoff

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnAcknowledgementARoundTripAfterAResentGeneEndsTheBackoff(bool cubic)
    {
        var connection = this.CreateClient();
        connection.AddRtt(RoundTripMics);
        Assert.Equal(TimeoutMics, connection.RetransmissionTimeout);
        SetCongestionControl(connection, cubic);
        var gene = this.SendGenes(connection, 1)[0];

        // The last datagram can have been acknowledged, and then the path works within the timeout: 600 ms <= 800 ms < 2_610 ms.
        Assert.Equal(1, this.AcknowledgeResentGene(connection, gene, RoundTripMics));
    }

    [Theory]
    [InlineData(500_000, true)] // Too early: an earlier datagram was acknowledged.
    [InlineData(800_000, false)] // Shorter than the shortest round trip that was measured, but not by a quarter: the last datagram may have been acknowledged.
    [InlineData(2_800_000, false)] // Much longer than the round trip, and still within the timeout.
    [InlineData(3_260_000, true)] // As long as the timeout.
    public void TheTimeOfAnAcknowledgementDecidesWhetherTheBackoffEnds(int elapsedMics, bool strict)
    {
        // Three quarters of the round trip are 750 ms, and the timeout is 1_000 + 1_000 / 4 + 4 x 500 + 10 (ack delay) = 3_260 ms.
        var connection = this.CreateClient();
        connection.AddRtt(1_000_000);
        Assert.Equal(3_260_000, connection.RetransmissionTimeout);
        connection.Taichi = 8;
        connection.ProcessAcknowledged(2, Mics.FastSystem - elapsedMics, true);
        Assert.Equal(strict ? 8 : 1, connection.Taichi);

        // The backoff stays strict, or the next acknowledgement ends it as well.
        connection.Taichi = 8;
        connection.ProcessAcknowledged(2, Mics.FastSystem - 1_000_000, true);
        Assert.Equal(strict ? 8 : 1, connection.Taichi);
    }

    [Fact]
    public void OnlySixteenAcknowledgementsOfResentGenesInARowEndTheBackoff()
    {
        var connection = this.CreateClient();
        connection.AddRtt(RoundTripMics);
        for (var i = 1; i <= 16; i++)
        {
            Assert.True(AcknowledgementOfAResentGeneEndsTheBackoff(connection), $"Acknowledgement {i} in a row.");
        }

        // If the timeout is shorter than the round trip, every gene is sent again before its acknowledgement arrives, and no gene is acknowledged after one datagram.
        // The interval must be able to grow then, so the 17th acknowledgement in a row leaves it.
        Assert.False(AcknowledgementOfAResentGeneEndsTheBackoff(connection));
        Assert.False(AcknowledgementOfAResentGeneEndsTheBackoff(connection));

        // The acknowledgement of a gene that was never sent says nothing about the path.
        connection.ProcessAcknowledged(0, Mics.FastSystem - RoundTripMics, true);
        Assert.Equal(8, connection.Taichi);
        Assert.False(AcknowledgementOfAResentGeneEndsTheBackoff(connection));

        // A gene that was sent once is acknowledged: the timeout is long enough for the round trip, and the acknowledgements of resent genes count from zero.
        connection.ProcessAcknowledged(1, Mics.FastSystem - RoundTripMics, true);
        Assert.Equal(1, connection.Taichi);
        for (var i = 1; i <= 16; i++)
        {
            Assert.True(AcknowledgementOfAResentGeneEndsTheBackoff(connection), $"Acknowledgement {i} in a row after a gene that was sent once.");
        }

        Assert.False(AcknowledgementOfAResentGeneEndsTheBackoff(connection));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnAcknowledgementBeforeTheLastDatagramCouldArriveMakesTheBackoffStrict(bool cubic)
    {
        var connection = this.CreateClient();
        connection.AddRtt(RoundTripMics);
        SetCongestionControl(connection, cubic);
        var genes = this.SendGenes(connection, 4);

        // The acknowledgement arrives at once, earlier than 0.75 x 800 ms = 600 ms after the last datagram. It answers the first datagram,
        // which had arrived: the gene was sent again because the timeout is shorter than the round trip, and the interval must not start over.
        Assert.Equal(8, this.AcknowledgeResentGene(connection, genes[0], 0));

        // From now on the acknowledgement of a resent gene does not end the backoff, although it arrives a round trip after the last datagram.
        Assert.Equal(8, this.AcknowledgeResentGene(connection, genes[1], RoundTripMics));

        // A gene that was sent once shows that the timeout is long enough again.
        Assert.NotNull(genes[2].Dispose(true));
        Assert.Equal(1, connection.Taichi);
        Assert.Equal(1, this.AcknowledgeResentGene(connection, genes[3], RoundTripMics));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnAcknowledgementLaterThanTheTimeoutMakesTheBackoffStrict(bool cubic)
    {
        var connection = this.CreateClient();
        connection.AddRtt(RoundTripMics);
        SetCongestionControl(connection, cubic);
        var genes = this.SendGenes(connection, 4);

        // The acknowledgement arrives 2_610 ms after the last datagram. Whichever datagram it answers, the round trip took as long as the timeout or longer.
        Assert.Equal(8, this.AcknowledgeResentGene(connection, genes[0], TimeoutMics));

        // From now on the acknowledgement of a resent gene does not end the backoff, although it arrives a round trip after the last datagram.
        Assert.Equal(8, this.AcknowledgeResentGene(connection, genes[1], RoundTripMics));

        // A gene that was sent once shows that the timeout is long enough again.
        Assert.NotNull(genes[2].Dispose(true));
        Assert.Equal(1, connection.Taichi);
        Assert.Equal(1, this.AcknowledgeResentGene(connection, genes[3], RoundTripMics));
    }

    [Theory]
    [InlineData(false, 8)] // The response arrives at once. It may answer the first datagram of the request, so the backoff stays (Karn's algorithm).
    [InlineData(true, 1)] // The response arrives 2_610 ms after the last datagram of the request, and ends the backoff like an acknowledgement in time.
    public async Task TheArrivalOfAResponseDoesNotMakeTheBackoffStrict(bool late, int expected)
    {
        var connection = this.CreateClient(new() { MaxTransmissions = 10, }); // The acknowledgement of the response is deferred, so nothing is sent for it.
        connection.AddRtt(RoundTripMics);
        SetCongestionControl(connection, false);
        var request = connection.TryCreateSendTransmission();
        Assert.NotNull(request);
        var completion = new TaskCompletionSource<NetResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiver = connection.TryCreateReceiveTransmission(request.TransmissionId, completion);
        Assert.NotNull(receiver);
        var gene = this.SendBlock(request, 1)[0];
        this.Resend(gene);
        if (late)
        {
            SetSentMics(gene, Mics.FastSystem - TimeoutMics);
        }

        // The response shows that the request has arrived, before the acknowledgement of the request does.
        connection.Taichi = 8;
        ReceiveFirstGene(connection, receiver.TransmissionId, 0);
        (await completion.Task.WaitAsync(WaitLimit, TestToken)).Return();
        Assert.Equal(expected, connection.Taichi);

        // The time of a response includes the time of the handler, so it shows neither a spurious retransmission nor a timeout that is too short.
        Assert.True(AcknowledgementOfAResentGeneEndsTheBackoff(connection));
    }

    [Theory]
    [InlineData(1, true, 2, true)] // The peer has received the gene twice, and both acknowledgements have arrived: the gene was sent again although the first datagram had arrived.
    [InlineData(1, true, 1, false)] // A single acknowledgement may answer either datagram.
    [InlineData(1, false, 2, false)] // The gene was sent once: the peer has acknowledged a duplicate of the network.
    [InlineData(2, true, 2, false)] // A burst of more genes is not watched: its second acknowledgement may answer the datagram of another gene.
    public void ASecondAcknowledgementOfAResentSingleGeneMakesTheBackoffStrict(int count, bool resent, int acknowledgements, bool strict)
    {
        var connection = this.CreateClient();
        connection.AddRtt(RoundTripMics);
        SetCongestionControl(connection, false);
        var transmission = connection.TryCreateSendTransmission();
        Assert.NotNull(transmission);
        var genes = this.SendBlock(transmission, count);
        if (resent)
        {
            this.Resend(genes[0]);
        }

        foreach (var x in genes)
        {// The acknowledgements arrive a round trip after the last datagram, so the first one does not tell which datagram it answers.
            SetSentMics(x, Mics.FastSystem - RoundTripMics);
        }

        for (var i = 0; i < acknowledgements; i++)
        {// The first acknowledgement ends the transmission, and the connection keeps its id for the second one.
            AcknowledgeBurst(connection, transmission.TransmissionId);
            Assert.True(transmission.IsDisposed);
        }

        Assert.Equal(!strict, AcknowledgementOfAResentGeneEndsTheBackoff(connection));
    }

    [Theory]
    [InlineData(2, true)] // The second acknowledgement of a request of more genes may answer the datagram of another gene.
    [InlineData(1, false)] // The request was sent once: the peer has acknowledged a duplicate of the network.
    public async Task OnlyAResentRequestOfASingleGeneIsWatchedAfterItsResponse(int count, bool resent)
    {
        var connection = this.CreateClient(new() { MaxTransmissions = 10, }); // The acknowledgement of the response is deferred, so nothing is sent for it.
        connection.AddRtt(RoundTripMics);
        SetCongestionControl(connection, false);
        var transmissionId = await this.RequestAndRespond(connection, count, resent);
        AcknowledgeBurst(connection, transmissionId);
        AcknowledgeBurst(connection, transmissionId);
        Assert.True(AcknowledgementOfAResentGeneEndsTheBackoff(connection));
    }

    [Theory]
    [InlineData(false, new[] { AckFrame.Burst, AckFrame.RepeatedBurst }, false)]
    [InlineData(true, new[] { AckFrame.Burst, AckFrame.RepeatedBurst }, false)]
    [InlineData(false, new[] { AckFrame.RepeatedBurst, AckFrame.Burst }, false)] // The acknowledgement of the first datagram was lost, so the second one was necessary.
    [InlineData(true, new[] { AckFrame.RepeatedBurst, AckFrame.Burst }, false)]
    [InlineData(false, new[] { AckFrame.Burst, AckFrame.RepeatedBurst, AckFrame.Burst }, true)] // Two datagrams were acknowledged.
    [InlineData(true, new[] { AckFrame.Burst, AckFrame.RepeatedBurst, AckFrame.Burst }, true)]
    public async Task ARepeatedAcknowledgementIsNotASecondOne(bool responded, int[] acknowledgements, bool strict)
    {// A frame that acknowledges several bursts is sent once more, which does not tell that the peer has received another datagram.
        var connection = this.CreateClient(new() { MaxTransmissions = 10, });
        connection.AddRtt(RoundTripMics);
        SetCongestionControl(connection, false);
        uint transmissionId;
        if (responded)
        {
            transmissionId = await this.RequestAndRespond(connection, 1, true);
        }
        else
        {
            var transmission = connection.TryCreateSendTransmission();
            Assert.NotNull(transmission);
            transmissionId = transmission.TransmissionId;
            var gene = Assert.Single(this.SendBlock(transmission, 1));
            this.Resend(gene);
            SetSentMics(gene, Mics.FastSystem - RoundTripMics);
        }

        foreach (var x in acknowledgements)
        {// Either kind completes the transmission.
            AcknowledgeBurst(connection, transmissionId, x);
            Assert.Equal(0, connection.SendTransmissionsCount);
        }

        Assert.Equal(!strict, AcknowledgementOfAResentGeneEndsTheBackoff(connection));
    }

    [Fact]
    public async Task AcknowledgementsOfAnotherRequestDoNotShowANeedlessRetransmission()
    {
        var connection = this.CreateClient(new() { MaxTransmissions = 10, });
        connection.AddRtt(RoundTripMics);
        SetCongestionControl(connection, false);
        var transmissionId = await this.RequestAndRespond(connection, 1, true);

        // The acknowledgements of another request that is gone tell nothing, and the connection still remembers the answered one.
        AcknowledgeBurst(connection, transmissionId ^ 1);
        AcknowledgeBurst(connection, transmissionId ^ 1);
        Assert.True(AcknowledgementOfAResentGeneEndsTheBackoff(connection));

        // The first acknowledgement is the one that every request gets, and one of another request is not the second one.
        AcknowledgeBurst(connection, transmissionId);
        AcknowledgeBurst(connection, transmissionId ^ 1);
        Assert.True(AcknowledgementOfAResentGeneEndsTheBackoff(connection));

        // The peer has received the request twice, so it was sent again although it had arrived.
        AcknowledgeBurst(connection, transmissionId);
        Assert.False(AcknowledgementOfAResentGeneEndsTheBackoff(connection));
    }

    [Theory]
    [InlineData(0, 75_000)] // Nothing was measured: the default of 100 ms stands for the round trip.
    [InlineData(1_000, 0)] // The sample is limited to 5 ms, so the real round trip may be a fraction of the estimate, and nothing is too early.
    [InlineData(5_000, 0)]
    [InlineData(5_001, 3_751)] // 5_001 - 5_001 / 4 (1_250).
    [InlineData(20_000, 15_000)]
    public void AnAcknowledgementIsTooEarlyBeforeThreeQuartersOfTheRoundTrip(int rttMics, int expected)
    {
        var connection = this.CreateClient();
        if (rttMics != 0)
        {
            connection.AddRtt(rttMics);
        }

        Assert.Equal(expected, connection.EarliestAckMics);
    }

    [Fact]
    public void ALateAcknowledgementMakesTheBackoffStrictAlsoAtTheLowerLimitOfTheEstimate()
    {
        // RetransmissionTimeout = 5 + 5 / 4 + 4 x 2.5 + 10 (ack delay) = 26.25 ms, and the acknowledgement arrives a second after the last datagram.
        var connection = this.CreateClient();
        connection.AddRtt(5_000);
        Assert.Equal((26_250, 0), (connection.RetransmissionTimeout, connection.EarliestAckMics));
        connection.Taichi = 8;
        connection.ProcessAcknowledged(2, Mics.FastSystem - 1_000_000, true);
        Assert.Equal(8, connection.Taichi);

        // No acknowledgement is too early at the limit, so this one would end the backoff if it were not strict.
        connection.ProcessAcknowledged(2, Mics.FastSystem, true);
        Assert.Equal(8, connection.Taichi);
    }

    [Fact]
    public void TheEarlyAcknowledgementOfAnOvertakenGeneDoesNotMakeTheBackoffStrict()
    {
        var connection = this.CreateClient();
        connection.AddRtt(RoundTripMics);
        var control = SetCongestionControl(connection, true);
        var gene = this.SendGenes(connection, 1)[0];

        // The gene is sent again because its loss was detected, and not because the timeout has passed. The early acknowledgement shows
        // that its datagram was overtaken. It says nothing about the timeout: it neither ends the backoff nor makes it strict.
        control.LossDetected(gene);
        Assert.Equal(8, this.AcknowledgeResentGene(connection, gene, 0));
        Assert.True(AcknowledgementOfAResentGeneEndsTheBackoff(connection));
    }

    [Fact]
    public void AnAcknowledgementOfTheTransmissionIdZeroDoesNotMakeTheBackoffStrict()
    {// The id 0 stands for none in the fields that remember a transmission: such a frame was taken for a second acknowledgement.
        var connection = this.CreateClient();
        connection.AddRtt(RoundTripMics);

        // No transmission has the id 0, and no resent gene was acknowledged before: the frame tells nothing about the timeout.
        AcknowledgeBurst(connection, 0);
        Assert.True(AcknowledgementOfAResentGeneEndsTheBackoff(connection));
    }

    #endregion

    #region RepeatedRequest

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARepeatedRequestMakesTheServerSendALostResponseAgain(bool cubic)
    {
        var responder = this.RegisterResponder(16);
        var server = this.CreateServer();
        var control = SetSlowPath(server, cubic);
        var gene = Assert.Single(this.Respond(server, responder));
        Assert.Null(server.AckQueue); // The request was acknowledged at once, with a priority frame.

        // The response left 100 ms more than a round trip ago (977.5 ms), and its timeout of 3.4 s has not passed: it is not sent again yet.
        SetSentMics(gene, Mics.FastSystem - server.SmoothedRtt - 100_000);
        this.Process(control);
        Assert.Single(this.datagrams);

        // The client sends the request again: neither the acknowledgement nor the response had arrived there, and the response would have by now.
        // The request is not handled again, and it is acknowledged again.
        ReceiveFirstGene(server, RequestId, responder.DataId);
        Assert.Equal(1, responder.Count);
        Assert.NotNull(server.AckQueue);
        Assert.Equal(RequestId, Assert.Single(server.AckQueue).ReceiveTransmission.TransmissionId);

        // The response leaves again in the next rounds of the sender, without waiting for the timeout.
        this.Process(control);
        Assert.Equal(2, this.datagrams.Count);
        Assert.Equal(2, gene.SendCount);
        Assert.Equal(SendGene.State.Resent, gene.CurrentState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARepeatedRequestDoesNotResendAResponseThatMayStillBeOnItsWay(bool cubic)
    {
        var responder = this.RegisterResponder(16);
        var server = this.CreateServer();
        var control = SetSlowPath(server, cubic);
        var gene = Assert.Single(this.Respond(server, responder));

        // The response left 60 ms ago: long enough to be sent again (MinimumRtt is 20 ms), but less than a round trip of 877.5 ms.
        // The client may have sent the request again before the response could arrive.
        SetSentMics(gene, Mics.FastSystem - (3 * server.MinimumRtt));
        ReceiveFirstGene(server, RequestId, responder.DataId);
        this.Process(control);
        Assert.Single(this.datagrams);
        Assert.Equal(1, gene.SendCount);
        Assert.Equal(SendGene.State.Sent, gene.CurrentState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARepeatedRequestResendsOnlyTheOverdueGenesOfAResponse(bool cubic)
    {
        var responder = this.RegisterResponder(FirstGeneFrame.MaxGeneLength + FollowingGeneFrame.MaxGeneLength + 1); // Three genes.
        var server = this.CreateServer();
        var control = SetSlowPath(server, cubic);
        var genes = this.Respond(server, responder);
        Assert.Equal(3, genes.Length);

        // The first and the last gene left 100 ms more than a round trip ago (977.5 ms), the second one 60 ms ago.
        var overdue = Mics.FastSystem - server.SmoothedRtt - 100_000;
        SetSentMics(genes[0], overdue);
        SetSentMics(genes[1], Mics.FastSystem - (3 * server.MinimumRtt));
        SetSentMics(genes[2], overdue);
        ReceiveFirstGene(server, RequestId, responder.DataId);
        this.Process(control);
        Assert.Equal(new[] { 2, 1, 2, }, genes.Select(x => x.SendCount).ToArray());
        Assert.Equal(5, this.datagrams.Count);
    }

    #endregion

    #region RoundTripHint

    [Theory]
    [InlineData(false)] // A client connection, and the server side that PrepareBidirectionalConnection() adds to it.
    [InlineData(true)] // A server connection, and the client side with which the server calls the client.
    public async Task TheOppositeSideStartsWithTheMeasuredRoundTripTime(bool accepted)
    {
        Connection connection = accepted ? this.CreateServer() : this.CreateClient();

        // The second sample: SmoothedRtt = 40_000 x 7 / 8 + 80_000 / 8 = 45_000, and RttVar = 20_000 x 3 / 4 + (80_000 - 45_000) / 4 = 23_750.
        connection.AddRtt(40_000);
        connection.AddRtt(80_000);
        var measured = (45_000, 40_000, 23_750, 80_000);
        Assert.Equal(measured, (connection.SmoothedRtt, connection.MinimumRtt, connection.RttVar, connection.LatestRtt));
        try
        {
            Connection opposite = connection is ServerConnection server ? server.PrepareBidirectionalConnection() : ((ClientConnection)connection).PrepareBidirectionalConnection();
            Assert.Equal(accepted, opposite.IsClient);

            // Both sides use the same path. Otherwise the new side would start with the default of 100 ms, and its first genes would be sent again too early on a slow path.
            Assert.Equal(measured, (opposite.SmoothedRtt, opposite.MinimumRtt, opposite.RttVar, opposite.LatestRtt));
        }
        finally
        {// The opposite side is registered at the terminal.
            await this.connections.Terminate(TestToken);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheFirstGeneReportsOnlyAMeasuredRoundTripTime(bool stream)
    {
        var connection = this.CreateClient();
        var mode = stream ? 1 : 0;

        // Nothing was measured. The estimate is the default of 100 ms, which the peer must not take as a sample: the hint is 0.
        Assert.Equal(100_000, connection.SmoothedRtt);
        Assert.Equal(0, connection.RttHint);
        Assert.Equal((mode, 0), await this.SendFirstGene(connection, stream));

        // After two samples the estimate is 40_000 x 7 / 8 + 80_000 / 8 = 45_000.
        connection.AddRtt(40_000);
        connection.AddRtt(80_000);
        Assert.Equal(45_000, connection.RttHint);
        Assert.Equal((mode, 45_000), await this.SendFirstGene(connection, stream));
    }

    [Fact]
    public void AReceiverIgnoresARoundTripHintOfZero()
    {
        var responder = this.RegisterResponder(16);
        var server = this.CreateServer();

        // The sender has measured nothing. The request is handled, and this side has still measured nothing.
        ReceiveFirstGene(server, RequestId, responder.DataId, 0);
        Assert.Equal(1, responder.Count);
        Assert.Equal((100_000, 0, 0), (server.SmoothedRtt, server.LatestRtt, server.RttHint));

        // The sender has measured 30 ms, which is the first sample of this side.
        ReceiveFirstGene(server, RequestId + 1, responder.DataId, 30_000);
        Assert.Equal(2, responder.Count);
        Assert.Equal((30_000, 30_000, 30_000, 30_000), (server.SmoothedRtt, server.MinimumRtt, server.LatestRtt, server.RttHint));
    }

    #endregion

    #region PacketRequest

    [Fact]
    public async Task AnUnansweredPacketRequestIsSentFourTimesUntilTheWaitEnds()
    {
        Assert.Equal(3, this.packets.MaxResendCount);

        // Nothing answers, because the datagrams stay in the queue of the sender.
        TimeSpan elapsed;
        for (var attempt = 1; ; attempt++)
        {
            var stopwatch = Stopwatch.StartNew();
            var (previous, longestPause) = (TimeSpan.Zero, TimeSpan.Zero);
            var request = this.packets.SendAndReceive<PingPacket, PingPacketResponse>(new NetAddress(IPAddress.Loopback, 12345), new PingPacket("unanswered"), 0, TestToken, EndpointResolution.Ipv4);
            while (!request.IsCompleted)
            {// The rounds of the sender thread.
                var current = stopwatch.Elapsed;
                Assert.True(current < TimeSpan.FromSeconds(20), "The request did not end.");
                longestPause = current - previous > longestPause ? current - previous : longestPause;
                previous = current;
                Mics.UpdateFastSystem();
                this.packets.ProcessSend(this.sender);
                await Task.Delay(1, TestToken);
            }

            Assert.Equal(NetResult.Timeout, (await request).Result);
            elapsed = stopwatch.Elapsed;
            longestPause = elapsed - previous > longestPause ? elapsed - previous : longestPause;
            if (longestPause < TimeSpan.FromSeconds(0.2) || attempt == 5)
            {
                break;
            }

            // The machine was so busy that the rounds stopped for a while. The last attempt has only half a second before the wait of the caller ends, so repeat the request.
            NetSender.ReturnQueuedMemory(this.datagrams);
            PrepareSender(this.sender);
        }

        // The request is sent at 0, 0.5, 1.0 and 1.5 s, and the wait of the caller (NetTerminal.PacketTransmissionTimeout) ends 2 s after the start:
        // the last attempt has as long as the others for its response.
        Assert.Equal(4, this.datagrams.Count);
        Assert.InRange(elapsed, TimeSpan.FromSeconds(1.8), TimeSpan.FromSeconds(20));
    }

    #endregion

    #region AckFrameWait

    [Theory]
    [InlineData(false, false)] // The Ack frame acknowledges every gene of a block below a position.
    [InlineData(false, true)] // It acknowledges a range of genes above a missing one.
    [InlineData(true, false)] // A stream.
    public async Task TheWaitOfAResentGeneRaisesTheRetransmissionTimeout(bool stream, bool range)
    {
        var connection = this.CreateClient();
        connection.AddRtt(20_000);
        Assert.Equal(75_000, connection.RetransmissionTimeout); // 20 + 20 / 4 + 4 x 10 + 10 (ack delay) ms.
        SetCongestionControl(connection, true);
        var transmission = connection.TryCreateSendTransmission();
        Assert.NotNull(transmission);
        var genes = stream ? await this.SendStreamGenes(transmission, 8) : this.SendBlock(transmission, 8);

        // The delay of the path has grown: two genes were sent again, and the Ack frame arrives 150 ms after the last datagram of the first one
        // and 100 ms after the last datagram of the second one.
        var first = range ? 1 : 0;
        this.Resend(genes[first]);
        this.Resend(genes[first + 1]);
        var sentMics = Mics.FastSystem - 150_000;
        SetSentMics(genes[first], sentMics);
        SetSentMics(genes[first + 1], sentMics + 50_000);
        if (range)
        {
            AcknowledgeBlock(connection, transmission.TransmissionId, 0, (1, 3));
        }
        else
        {
            AcknowledgeBlock(connection, transmission.TransmissionId, 2);
        }

        var longestWait = Mics.FastSystem - sentMics; // The longest wait that the connection has seen is between 150 ms and this.
        Assert.Equal(6, connection.GetCongestionControl().NumberInFlight);

        // A wait is no round-trip sample, because the acknowledgement may answer the first datagram of the gene.
        Assert.Equal((20_000, 20_000, 20_000), (connection.SmoothedRtt, connection.MinimumRtt, connection.LatestRtt));

        // Whichever datagram was acknowledged, its round trip took at least the wait. RttVar is raised to (the longest wait - SmoothedRtt) / 4 = 32.5 ms,
        // which makes the timeout 20 + 20 / 4 + 4 x 32.5 + 10 = 165 ms: the longest wait + SmoothedRtt / 4 + the ack delay.
        var margin = (20_000 / 4) + NetConstants.AckDelayMics;
        Assert.InRange(connection.RetransmissionTimeout, 150_000 + margin, longestWait + margin);
    }

    [Fact]
    public void ANormalWaitOfAResentGeneLeavesTheRetransmissionTimeout()
    {
        var connection = this.CreateClient();
        connection.AddRtt(RoundTripMics);
        SetCongestionControl(connection, true);
        var transmission = connection.TryCreateSendTransmission();
        Assert.NotNull(transmission);
        var genes = this.SendBlock(transmission, 8);

        // The Ack frame arrives a round trip of 800 ms after the last datagram. The timeout covers every wait below SmoothedRtt + 4 x RttVar = 800 + 1_600 ms,
        // and a shorter wait never lowers it.
        this.Resend(genes[0]);
        SetSentMics(genes[0], Mics.FastSystem - RoundTripMics);
        AcknowledgeBlock(connection, transmission.TransmissionId, 1);
        Assert.Equal(7, connection.GetCongestionControl().NumberInFlight);
        Assert.Equal((TimeoutMics, 400_000), (connection.RetransmissionTimeout, connection.RttVar));
        Assert.Equal((RoundTripMics, RoundTripMics, RoundTripMics), (connection.SmoothedRtt, connection.MinimumRtt, connection.LatestRtt));
    }

    [Fact]
    public void TheWaitOfAResentGeneCountsUpToTheLongestRoundTripTime()
    {
        var connection = this.CreateClient();
        connection.AddRtt(20_000);
        SetCongestionControl(connection, true);
        var transmission = connection.TryCreateSendTransmission();
        Assert.NotNull(transmission);
        var genes = this.SendBlock(transmission, 8);

        // The Ack frame arrives 3 s after the last datagram. A wait counts up to a second, like a round-trip sample (Connection.UpperRttLimit):
        // RttVar = (1_000_000 - 20_000) / 4 = 245_000, and the timeout is 20 + 20 / 4 + 4 x 245 + 10 = 1_015 ms, although the wait was longer.
        this.Resend(genes[0]);
        SetSentMics(genes[0], Mics.FastSystem - 3_000_000);
        AcknowledgeBlock(connection, transmission.TransmissionId, 1);
        Assert.Equal(7, connection.GetCongestionControl().NumberInFlight);
        Assert.Equal((1_015_000, 245_000), (connection.RetransmissionTimeout, connection.RttVar));
        Assert.Equal((20_000, 20_000, 20_000), (connection.SmoothedRtt, connection.MinimumRtt, connection.LatestRtt));
    }

    [Theory]
    [InlineData(false)] // The Ack frame of a burst.
    [InlineData(true)] // The Ack frame of a block, with which an older peer acknowledges the genes of a burst.
    public void TheWaitOfAResentBurstGeneLeavesTheRetransmissionTimeout(bool blockFormat)
    {
        var connection = this.CreateClient();
        connection.AddRtt(20_000);
        SetCongestionControl(connection, false);
        var transmission = connection.TryCreateSendTransmission();
        Assert.NotNull(transmission);
        var gene = this.SendBlock(transmission, 1)[0];
        Assert.Equal(NetTransmissionMode.Burst, transmission.Mode);

        // The same wait of 150 ms raises the timeout for a gene of a block. A burst is acknowledged as a whole and without the wait.
        this.Resend(gene);
        SetSentMics(gene, Mics.FastSystem - 150_000);
        if (blockFormat)
        {
            AcknowledgeBlock(connection, transmission.TransmissionId, 1);
        }
        else
        {
            AcknowledgeBurst(connection, transmission.TransmissionId);
        }

        Assert.True(transmission.IsDisposed);
        Assert.Equal((75_000, 10_000), (connection.RetransmissionTimeout, connection.RttVar));
        Assert.Equal((20_000, 20_000, 20_000), (connection.SmoothedRtt, connection.MinimumRtt, connection.LatestRtt));
    }

    #endregion

    private static bool AcknowledgementOfAResentGeneEndsTheBackoff(Connection connection)
    {// A gene that was sent twice is acknowledged a round trip of 800 ms after its last datagram: not earlier than 600 ms, and earlier than the timeout.
        // A gene that was acknowledged after one datagram has added a sample of 800 ms or more, which leaves the timeout above 2 s.
        Assert.Equal(RoundTripMics, connection.MinimumRtt);
        Assert.InRange(connection.RetransmissionTimeout, 2 * RoundTripMics, int.MaxValue);
        connection.Taichi = 8;
        connection.ProcessAcknowledged(2, Mics.FastSystem - RoundTripMics, true);
        return connection.Taichi == 1;
    }

    private static ICongestionControl SetCongestionControl(Connection connection, bool cubic)
    {// No thread processes this control, so only the test sends a gene again.
        ICongestionControl control = cubic ? new CubicCongestionControl(connection) : new NoCongestionControl();
        connection.CongestionControl = control;
        return control;
    }

    private static ICongestionControl SetSlowPath(Connection connection, bool cubic)
    {// A round trip of a second, and a single sample of 20 ms: SmoothedRtt = 1_000_000 x 7 / 8 + 20_000 / 8 = 877_500, while MinimumRtt is 20 ms,
        // so a gene may be sent again 20 ms after its last datagram. RttVar = 500_000 x 3 / 4 + (877_500 - 20_000) / 4 = 589_375,
        // and RetransmissionTimeout = 877_500 + 877_500 / 4 + 4 x 589_375 + 10_000 (ack delay) = 3_464_375.
        connection.AddRtt(1_000_000);
        connection.AddRtt(20_000);
        Assert.Equal((877_500, 20_000, 3_464_375), (connection.SmoothedRtt, connection.MinimumRtt, connection.RetransmissionTimeout));
        return SetCongestionControl(connection, cubic);
    }

    private static void AcknowledgeBurst(Connection connection, uint transmissionId, int kind = AckFrame.Burst)
    {// The Ack frame of a completed burst: int -1 or -2, uint TransmissionId.
        var frame = BytePool.Default.Rent(8).AsMemory(0, 8);
        BitConverter.TryWriteBytes(frame.Span, kind);
        BitConverter.TryWriteBytes(frame.Span.Slice(4), transmissionId);
        connection.ProcessReceive_Ack(frame);
        frame.Return();
    }

    private static void AcknowledgeBlock(Connection connection, uint transmissionId, int successiveReceivedPosition, (int Start, int End)? range = null)
    {// The Ack frame of a block: int MaxReceivePosition, uint TransmissionId, int SuccessiveReceivedPosition, ushort NumberOfPairs, { int StartGene, int EndGene } x pairs.
        // It acknowledges the genes below the position, and those from the start of the range up to its end (exclusive).
        var length = range is null ? 14 : 22;
        var frame = BytePool.Default.Rent(length).AsMemory(0, length);
        frame.Span.Clear();
        BitConverter.TryWriteBytes(frame.Span, 1_000); // The receive window. 0 would tell that the receiver has discarded the transmission.
        BitConverter.TryWriteBytes(frame.Span.Slice(4), transmissionId);
        BitConverter.TryWriteBytes(frame.Span.Slice(8), successiveReceivedPosition);
        if (range is { } x)
        {
            BitConverter.TryWriteBytes(frame.Span.Slice(12), (ushort)1);
            BitConverter.TryWriteBytes(frame.Span.Slice(14), x.Start);
            BitConverter.TryWriteBytes(frame.Span.Slice(18), x.End);
        }

        connection.ProcessReceive_Ack(frame);
        frame.Return();
    }

    private static void ReceiveFirstGene(Connection connection, uint transmissionId, ulong dataId, int rttHint = 0)
    {// The first gene of a block of one gene, which is complete with it: ushort TransmissionMode (0: block), uint TransmissionId, ushort DataControl, int RttHint, int TotalGenes,
        // uint DataKind (0: a block for a responder), ulong DataId, and one byte of data.
        var length = FirstGeneFrame.LengthExcludingFrameType + 1;
        var packet = BytePool.Default.Rent(length).AsMemory(0, length);
        packet.Span.Clear();
        BitConverter.TryWriteBytes(packet.Span.Slice(2), transmissionId);
        BitConverter.TryWriteBytes(packet.Span.Slice(6), (ushort)DataControl.Valid);
        BitConverter.TryWriteBytes(packet.Span.Slice(8), rttHint);
        BitConverter.TryWriteBytes(packet.Span.Slice(12), 1);
        BitConverter.TryWriteBytes(packet.Span.Slice(20), dataId);
        connection.ProcessReceive_FirstGene(packet);
        packet.Return();
    }

    private static (int Mode, int RttHint) ReadFirstGene(Connection connection, NetSender.Item datagram)
    {// A datagram of a connection: the packet header with the salt at 4, the nonce, and the encrypted frame.
        // The frame of a first gene: ushort FrameType, ushort TransmissionMode, uint TransmissionId, ushort DataControl, int RttHint (at 10), ...
        var bytes = datagram.MemoryOwner.Span.ToArray(); // The gene still owns the datagram, and it is decrypted in place.
        var salt = BitConverter.ToUInt32(bytes.AsSpan(4));
        var nonce = BitConverter.ToUInt64(bytes.AsSpan(PacketHeader.Length));
        var frame = bytes.AsSpan(PacketHeader.Length + ProtectedPacket.Length);
        Assert.True(connection.TryDecrypt(salt, nonce, frame, frame.Length, out var written));
        Assert.InRange(written, FirstGeneFrame.Length, frame.Length);
        Assert.Equal(FrameType.FirstGene, (FrameType)BitConverter.ToUInt16(frame));
        return (BitConverter.ToUInt16(frame.Slice(2)), BitConverter.ToInt32(frame.Slice(10)));
    }

    private static SendGene[] GetGenes(SendTransmission transmission)
    {
        if (transmission.Mode == NetTransmissionMode.Burst)
        {
            return [.. new[] { "gene0", "gene1", "gene2", }.Take(transmission.GeneSerialMax).Select(x => GetField<SendGene>(transmission, x))];
        }

        var chain = GetField<SendGene.GoshujinClass>(transmission, "genes").GeneSerialListChain;
        return [.. Enumerable.Range(0, transmission.GeneSerialMax).Select(x => chain.GetOrDefault(x)!)];
    }

    private static void SetSentMics(SendGene gene, long mics)
        => typeof(SendGene).GetField("<SentMics>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(gene, mics);

    private static void PrepareSender(NetSender sender)
        => typeof(NetSender).GetMethod("Prepare", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sender, null); // A new round with the full capacity.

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

    private ClientConnection CreateClient(ConnectionAgreement? agreement = null)
    {// The connection is not registered, and nothing answers at its endpoint.
        var connection = new ClientConnection(this.packets, this.connections, 12345, Alternative.NetNode, new(0, new IPEndPoint(IPAddress.Loopback, 12345)));
        connection.Initialize(agreement ?? new(), new byte[Connection.EmbryoSize]);
        this.opened.Add(connection);
        return connection;
    }

    private ServerConnection CreateServer()
    {// The server side of a connection that a client has opened. The test delivers the frames of the client.
        var connection = new ServerConnection(this.packets, this.connections, 12345, Alternative.NetNode, new(0, new IPEndPoint(IPAddress.Loopback, 12345)));
        connection.Initialize(new(), new byte[Connection.EmbryoSize]);
        this.opened.Add(connection);
        return connection;
    }

    private BlockResponder RegisterResponder(int responseLength)
    {// A registered responder cannot be replaced, so each test uses its own id.
        var responder = new BlockResponder((ulong)Interlocked.Increment(ref lastDataId), responseLength);
        this.fixture.NetUnit.Responders.Register(responder);
        return responder;
    }

    private SendGene[] SendGenes(Connection connection, int count)
    {// Genes that the test acknowledges one by one, each sent once. They use the congestion control that the connection has now.
        var transmission = new SendTransmission(connection, 42);
        var genes = new SendGene[count];
        for (var i = 0; i < count; i++)
        {
            genes[i] = new SendGene(transmission);
            genes[i].SetSend(PacketPool.Rent().AsMemory(0, PacketHeader.Length));
            Assert.True(genes[i].Send_NotThreadSafe(this.sender, 0));
        }

        this.sent.AddRange(genes);
        return genes;
    }

    private SendGene[] SendBlock(SendTransmission transmission, int count)
    {// A block of this number of genes, each sent once. Up to three genes are a burst, which is sent without flow control.
        var length = count == 1 ? 16 : FirstGeneFrame.MaxGeneLength + ((count - 2) * FollowingGeneFrame.MaxGeneLength) + 1;
        var block = BytePool.Default.Rent(length).AsMemory(0, length);
        try
        {
            Assert.Equal(NetResult.Success, transmission.SendBlock(0, 1, block, null));
        }
        finally
        {
            block.Return();
        }

        Assert.Equal(count, transmission.GeneSerialMax);
        Assert.Equal(count <= 3 ? NetTransmissionMode.Burst : NetTransmissionMode.Block, transmission.Mode);
        for (var i = 0; i < count; i++)
        {// A burst leaves at once, the genes of a larger block one by one.
            transmission.ProcessSingleSend(this.sender);
        }

        var genes = GetGenes(transmission);
        Assert.All(genes, x => Assert.Equal(1, x.SendCount));
        return genes;
    }

    private async Task<SendGene[]> SendStreamGenes(SendTransmission transmission, int count)
    {// The first genes of a stream that is still written, each sent once.
        const int MaxLength = 100_000;
        Assert.Equal(NetResult.Success, transmission.SendStream(MaxLength));
        var data = new byte[FirstGeneFrame.MaxGeneLength + ((count - 1) * FollowingGeneFrame.MaxGeneLength)];
        Assert.Equal(NetResult.Success, await new SendStream(transmission, MaxLength, 0).Send(data, TestToken));
        Assert.Equal(count, transmission.GeneSerialMax);
        for (var i = 0; i < count; i++)
        {
            transmission.ProcessSingleSend(this.sender);
        }

        var genes = GetGenes(transmission);
        Assert.All(genes, x => Assert.Equal(1, x.SendCount));
        return genes;
    }

    private void Resend(SendGene gene)
    {// A gene is sent again only after the shortest round trip has passed, so its last datagram is moved into the past first.
        var sendCount = gene.SendCount;
        SetSentMics(gene, Mics.FastSystem - Mics.FromSeconds(10));
        Assert.True(gene.Resend_NotThreadSafe(this.sender, 0));
        Assert.Equal(sendCount + 1, gene.SendCount);
        Assert.Equal(SendGene.State.Resent, gene.CurrentState);
    }

    private int AcknowledgeResentGene(Connection connection, SendGene gene, int elapsedMics)
    {// The gene is sent again while the backoff is 8, and it is acknowledged this long after the last datagram (0: at once). Returns the backoff after that.
        this.Resend(gene);
        connection.Taichi = 8;
        if (elapsedMics > 0)
        {
            SetSentMics(gene, Mics.FastSystem - elapsedMics);
        }

        Assert.Null(gene.Dispose(true)); // Either datagram may have been acknowledged (Karn's algorithm), so this is no round-trip sample.
        return connection.Taichi;
    }

    private async Task<uint> RequestAndRespond(ClientConnection connection, int count, bool resent)
    {// The response arrives a round trip after the last datagram of the request and before its acknowledgement, and the caller releases the request. Returns the id of the request.
        var request = connection.TryCreateSendTransmission();
        Assert.NotNull(request);
        var transmissionId = request.TransmissionId;
        var completion = new TaskCompletionSource<NetResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiver = connection.TryCreateReceiveTransmission(transmissionId, completion);
        Assert.NotNull(receiver);
        var genes = this.SendBlock(request, count);
        if (resent)
        {
            this.Resend(genes[0]);
        }

        foreach (var x in genes)
        {
            SetSentMics(x, Mics.FastSystem - RoundTripMics);
        }

        ReceiveFirstGene(connection, receiver.TransmissionId, 0);
        (await completion.Task.WaitAsync(WaitLimit, TestToken)).Return();
        request.Dispose();
        return transmissionId;
    }

    private SendGene[] Respond(ServerConnection server, BlockResponder responder)
    {// The request arrives, the handler answers, and the genes of the response are sent once.
        ReceiveFirstGene(server, RequestId, responder.DataId);
        Assert.Equal(1, responder.Count);
        Assert.Equal(NetResult.Success, responder.Result);
        var response = Assert.Single(GetField<SendTransmission.GoshujinClass>(server, "sendTransmissions"));
        Assert.Equal(RequestId, response.TransmissionId);
        Assert.Equal(NetTransmissionMode.Burst, response.Mode);
        response.ProcessSingleSend(this.sender);
        var genes = GetGenes(response);
        Assert.All(genes, x => Assert.Equal(1, x.SendCount));
        Assert.Equal(genes.Length, this.datagrams.Count);
        return genes;
    }

    private void Process(ICongestionControl control)
    {// Rounds of the sender thread. CubicCongestionControl sends one gene again per round on a slow path.
        for (var i = 0; i < 3; i++)
        {
            PrepareSender(this.sender);
            control.Process(this.sender, 1_000, 1d);
        }
    }

    private async Task<(int Mode, int RttHint)> SendFirstGene(ClientConnection connection, bool stream)
    {// Starts a block or a stream, and reads its first gene as the peer does.
        var transmission = connection.TryCreateSendTransmission();
        Assert.NotNull(transmission);
        if (stream)
        {
            Assert.Equal(NetResult.Success, transmission.SendStream(5_000));
            Assert.Equal(NetResult.Success, await new SendStream(transmission, 5_000, 0).Send(new byte[100], TestToken));
            Assert.Equal(1, transmission.GeneSerialMax);
            transmission.ProcessSingleSend(this.sender);
        }
        else
        {
            this.SendBlock(transmission, 1);
        }

        return ReadFirstGene(connection, this.datagrams.Last());
    }

    private sealed class BlockResponder : INetResponder
    {// Answers with a block of the specified length, and counts how often a request is handled.
        private readonly int responseLength;
        private int count;

        public BlockResponder(ulong dataId, int responseLength)
        {
            this.DataId = dataId;
            this.responseLength = responseLength;
        }

        public ulong DataId { get; }

        public int Count => Volatile.Read(ref this.count);

        public NetResult Result { get; private set; } = NetResult.UnknownError;

        public void Respond(TransmissionContext transmissionContext)
        {
            Interlocked.Increment(ref this.count);
            transmissionContext.Return();
            var response = BytePool.Default.Rent(this.responseLength).AsMemory(0, this.responseLength);
            try
            {// The transmission copies the block into its genes.
                this.Result = transmissionContext.SendAndForget(response, this.DataId);
            }
            finally
            {
                response.Return();
            }
        }
    }
}
