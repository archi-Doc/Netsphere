// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Net;
using System.Reflection;
using Arc.Crypto;
using Netsphere;
using Netsphere.Core;
using Netsphere.Responder;
using Xunit;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// Requests and transfers over a link whose datagrams overtake each other, get lost at random or in bursts, or take longer from one moment to the next (see <see cref="NetworkLink"/>).<br/>
/// <see cref="LinkRecoveryAuditTest"/> covers single transfers over a link with loss, a limited rate, or an interruption.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class LinkRecoveryTest
{
    private const int Requests = 60;
    private const int RequestLimitMilliseconds = 4_000; // The transmission timeout of an application that does not change it (the fixture waits 1,000 s). A request that takes longer has failed.

    private readonly NetFixture fixture;

    public LinkRecoveryTest(NetFixture fixture)
    {
        this.fixture = fixture;
        this.fixture.NetUnit.Responders.Register(MemoryResponder.Instance);
    }

    [Fact]
    public async Task RequestsWhoseDatagramsOvertakeEachOtherAreNotSentAgain()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var link = this.CreateLink();
        link.DelayMilliseconds = 10;
        link.JitterMilliseconds = 5;
        using var connection = await this.fixture.NetUnit.NetTerminal.Connect(link.GetNode(Alternative.NetNode.PublicKey), Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);
        var server = this.FindServerConnection(connection.ConnectionId);
        Assert.NotNull(server);

        // 3,000 bytes are a burst of three datagrams (1,230 + 1,248 + 525 bytes with the header of the block), and so is the response that returns them.
        // Each datagram is delayed by 10 ms and up to 5 ms more, so the first one of a burst is the first to arrive only in one of three bursts.
        var block = new byte[3_000];
        new Random(3_000).NextBytes(block);
        var stopwatch = Stopwatch.StartNew();
        for (var i = 0; i < Requests; i++)
        {
            var response = await connection.SendAndReceive<Memory<byte>, Memory<byte>>(block, 0, timeout.Token);
            Assert.Equal(NetResult.Success, response.Result);
            Assert.True(block.AsSpan().SequenceEqual(response.Value.Span));
        }

        stopwatch.Stop();
        var report = $"{stopwatch.ElapsedMilliseconds} ms. {Describe(link, connection, server)}";
        TestContext.Current.TestOutputHelper?.WriteLine(report);
        Assert.Equal(Requests * 3, connection.SendCount);
        Assert.Equal(Requests * 3, server.SendCount);

        // Nothing is lost, so nothing has to be sent again: the datagrams that arrive before the first one of their burst are kept for it.
        // If they were dropped, two of three bursts (40 of 60) would be sent again after a timeout, with all of their three datagrams: 120 in each direction.
        // The client sends the requests, which the server puts together, and the server sends the responses.
        Assert.True(connection.ResendCount < Requests, report);
        Assert.True(server.ResendCount < Requests, report);

        // A request takes a round trip of 20 to 30 ms and a few milliseconds more: 2 s in total. With a timeout for two of three bursts in each direction it took 19 s.
        Assert.True(stopwatch.ElapsedMilliseconds < 15_000, report);
    }

    [Fact]
    public async Task RequestsGetThroughHeavyLossWithoutLongWaits()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var link = this.CreateLink();
        using var connection = await this.fixture.NetUnit.NetTerminal.Connect(link.GetNode(Alternative.NetNode.PublicKey), Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);
        var server = this.FindServerConnection(connection.ConnectionId);
        Assert.NotNull(server);

        link.LossRatio = 0.3;
        var (succeeded, milliseconds) = await SendSmallRequests(connection, timeout.Token);
        link.LossRatio = 0;

        // The request and its response both arrive at the first attempt with 0.7 x 0.7 = 0.49, so about half of the requests wait for a retransmission, some of them several times.
        // The timeout of this link is 16 to 26 ms (the round-trip time counts as at least 5 ms: 5 + 5 / 4 + 4 x the variation of 0 to 2.5 + 10) and doubles with each attempt, up to 1 s. The median is the mean of the 30th and the 31st of the 60 sorted times.
        Array.Sort(milliseconds);
        var median = (milliseconds[(Requests / 2) - 1] + milliseconds[Requests / 2]) / 2;
        var thirdQuartile = milliseconds[(Requests * 3 / 4) - 1];
        var report = $"{succeeded} of {Requests} requests succeeded, median {median:F0} ms, three of four within {thirdQuartile:F0} ms, longest {milliseconds[Requests - 1]:F0} ms. {Describe(link, connection, server)}";
        TestContext.Current.TestOutputHelper?.WriteLine(report);

        // The random numbers of the link lose eight datagrams of the client in a row (the 125th to the 132nd). A request that meets them takes 3.1 to 3.3 s, which is the backoff and not a defect.
        Assert.True(succeeded >= 57, report);
        Assert.True(median < 300, report);

        // The median does not see the retransmissions when a few more than half of the requests need none, so the 45th of the 60 times is limited as well:
        // more than a quarter of the requests waits for a retransmission (0.51 x 60 = 31 on average).
        // It is 30 to 70 ms, up to 150 ms on a computer without a free processor, and 1 s if every retransmission waits for the longest interval because the backoff does not end.
        Assert.True(thirdQuartile < 500, report);
        Assert.True(connection.IsOpen);
    }

    [Fact]
    public async Task RequestsGetThroughBurstsOfLoss()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var link = this.CreateLink();
        using var connection = await this.fixture.NetUnit.NetTerminal.Connect(link.GetNode(Alternative.NetNode.PublicKey), Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);
        var server = this.FindServerConnection(connection.ConnectionId);
        Assert.NotNull(server);

        // One datagram of twenty starts a burst, which loses every datagram of its direction for 25 to 75 ms: the first retransmissions of a request are lost as well.
        link.LossBurstMilliseconds = 50;
        link.LossRatio = 0.05;
        var (succeeded, milliseconds) = await SendSmallRequests(connection, timeout.Token);
        link.LossRatio = 0;

        // A request is sent again until the burst is over. If it were not sent again, each burst would end a request, because it loses the next request or response of its direction.
        // Each of the four datagrams of a request (the request, the response and their two acknowledgements) starts a burst with 5 %: 1 - 0.95^4 = 19 %, about one request of five.
        var report = $"{succeeded} of {Requests} requests succeeded, longest {milliseconds.Max():F0} ms. {Describe(link, connection, server)}";
        TestContext.Current.TestOutputHelper?.WriteLine(report);
        Assert.True(link.LostFromClient + link.LostFromServer > 0, report);
        Assert.True(succeeded >= 57, report);
        Assert.True(connection.IsOpen);
    }

    [Fact]
    public async Task ABlockArrivesIntactOverALossyLink()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var link = this.CreateLink();
        using var connection = await this.fixture.NetUnit.NetTerminal.Connect(link.GetNode(Alternative.NetNode.PublicKey), Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);
        var server = this.FindServerConnection(connection.ConnectionId);
        Assert.NotNull(server);

        // 500,000 bytes are 401 datagrams, of which about 40 are lost, and so are some of the datagrams that replace them and of the acknowledgements.
        var block = new byte[500_000];
        new Random(500_000).NextBytes(block);
        link.LossRatio = 0.1;
        var stopwatch = Stopwatch.StartNew();
        var transfer = connection.GetService<IStreamService>().GetHash(block);
        var arrived = await Task.WhenAny(transfer, Task.Delay(TimeSpan.FromSeconds(30), timeout.Token)) == transfer;
        stopwatch.Stop();
        link.LossRatio = 0;

        // The transfer takes about half a second. A datagram that is lost and not sent again would leave the block incomplete for good, so the wait is limited.
        var report = $"{stopwatch.ElapsedMilliseconds} ms. {Describe(link, connection, server)}";
        TestContext.Current.TestOutputHelper?.WriteLine(report);
        Assert.True(arrived, report);
        Assert.True(link.LostFromClient > 0, report);

        // The server returns the hash of the block that it has put together.
        Assert.Equal(FarmHash.Hash64(block), await transfer);
        Assert.True(connection.IsOpen);
    }

    [Fact]
    public async Task ATransferKeepsItsPaceWhenTheDelayOfThePathGrows()
    {
        const int Length = 2_000_000;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var block = new byte[Length];
        new Random(Length).NextBytes(block);
        var report = string.Empty;

        // A machine that stands still for 30 ms at the start of the transfer can end slow start while the window is small. That is right, but it proves nothing here, so another transfer is started.
        // If the reduction by the premature timeouts is not taken back, the window does not grow in any of them.
        for (var i = 0; i < 5; i++)
        {
            using var link = this.CreateLink();
            link.DelayMilliseconds = 10;
            using var connection = await this.fixture.NetUnit.NetTerminal.Connect(link.GetNode(Alternative.NetNode.PublicKey), Connection.ConnectMode.NoReuse);
            Assert.NotNull(connection);
            var server = this.FindServerConnection(connection.ConnectionId);
            Assert.NotNull(server);

            // The fixture limits a block to 1,000,000 bytes. Each side has its own copy of the agreement of this connection.
            connection.Agreement.MaxBlockSize = Length + 100;
            server.Agreement.MaxBlockSize = Length + 100;
            var transfer = connection.SendAndReceive<Memory<byte>, Memory<byte>>(block, 0, timeout.Token);

            // The round trip grows from 20 ms to 200 ms when slow start has doubled the window at least once. The timeout is far below the new round trip then, so datagrams are sent again that are not lost.
            var before = GetWindow(connection);
            while (before < 20 && !transfer.IsCompleted)
            {
                await Task.Delay(10, timeout.Token);
                before = GetWindow(connection);
            }

            link.DelayMilliseconds = 100;

            // The first acknowledgements that take 200 ms show that the timeouts were premature. The window returns to its size before them, and slow start doubles it with each further round trip:
            // after a second it is 3 to 10 times as large. If the reduction is not taken back, slow start has ended, and the window is at most half as large again.
            await Task.Delay(1_000, timeout.Token);
            var after = GetWindow(connection);
            report += $"Window {before:F0} -> {after:F0}. {Describe(link, connection, server)}\r\n";
            if (connection.ResendCount == 0 || after < before * 2)
            {
                continue;
            }

            var response = await transfer;
            Assert.Equal(NetResult.Success, response.Result);
            Assert.True(block.AsSpan().SequenceEqual(response.Value.Span));
            Assert.Equal(0L, link.LostFromClient + link.LostFromServer);
            Assert.True(connection.IsOpen);
            TestContext.Current.TestOutputHelper?.WriteLine(report);
            return;
        }

        Assert.Fail(report);
    }

    private static async Task<(int Succeeded, double[] Milliseconds)> SendSmallRequests(ClientConnection connection, CancellationToken cancellationToken)
    {// Sends the requests one after the other, each with its own number, and measures them.
        var milliseconds = new double[Requests];
        var succeeded = 0;
        var data = new byte[32];
        for (var i = 0; i < Requests; i++)
        {
            BitConverter.TryWriteBytes(data, i);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(RequestLimitMilliseconds);
            var started = Stopwatch.GetTimestamp();
            var response = await connection.SendAndReceive<Memory<byte>, Memory<byte>>(data, 0, limit.Token);
            milliseconds[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (response.Result == NetResult.Success && data.AsSpan().SequenceEqual(response.Value.Span))
            {
                succeeded++;
            }
        }

        return (succeeded, milliseconds);
    }

    private static string Describe(NetworkLink link, Connection client, Connection server)
        => $"The link lost {link.LostFromClient} of {link.ReceivedFromClient} and {link.LostFromServer} of {link.ReceivedFromServer} datagrams. The client sent {client.SendCount} and {client.ResendCount} again, the server {server.SendCount} and {server.ResendCount} again.";

    private static double GetWindow(Connection connection)
        => (double)typeof(CubicCongestionControl).GetField("cwnd", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connection.GetCongestionControl())!;

    private NetworkLink CreateLink()
        => new(new IPEndPoint(IPAddress.Loopback, Alternative.NetNode.Address.Port));

    private ServerConnection? FindServerConnection(ulong connectionId)
    {
        var connectionTerminal = this.fixture.NetUnit.Alternative!.ConnectionTerminal;
        var connections = (ServerConnection.GoshujinClass)typeof(ConnectionTerminal).GetField("serverConnections", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connectionTerminal)!;
        using (connections.LockObject.EnterScope())
        {
            return connections.ConnectionIdChain.TryGetValue(connectionId, out var connection) ? connection : null;
        }
    }
}
