// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Net;
using System.Reflection;
using Netsphere;
using Netsphere.Responder;
using Xunit;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// Transfers over a link with a delay, packet loss, a limited rate, or an interruption (see <see cref="NetworkLink"/>).<br/>
/// The loss does not depend on the build configuration, unlike <see cref="PacketLossReviewTest"/>.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class LinkRecoveryAuditTest
{
    private readonly NetFixture fixture;

    public LinkRecoveryAuditTest(NetFixture fixture)
    {
        this.fixture = fixture;
        this.fixture.NetUnit.Responders.Register(MemoryResponder.Instance);
    }

    [Theory]
    [InlineData(0.02)]
    [InlineData(0.05)]
    public async Task LossIsRepairedWithoutResendingWhatHasArrived(double ratio)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var link = this.CreateLink();
        link.DelayMilliseconds = 10;
        using var connection = await this.fixture.NetUnit.NetTerminal.Connect(link.GetNode(Alternative.NetNode.PublicKey), Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);
        var server = this.FindServerConnection(connection.ConnectionId);
        Assert.NotNull(server);

        link.LossRatio = ratio;
        await Echo(connection, 600_000, timeout.Token);
        link.LossRatio = 0;

        // About one gene is resent for each lost gene, and a lost acknowledgement is repeated by the next one (see AckRecoveryAuditTest).
        // The limit is generous, because an acknowledgement that is late on a busy computer causes a round of retransmissions.
        var lost = link.LostFromClient + link.LostFromServer;
        Assert.True(lost > 0);
        var resent = connection.ResendCount + server.ResendCount;
        Assert.True(resent * 2 <= connection.SendCount + server.SendCount, $"Lost {link.LostFromClient}/{link.ReceivedFromClient} and {link.LostFromServer}/{link.ReceivedFromServer}, resent {connection.ResendCount} and {server.ResendCount}.");
        Assert.True(connection.IsOpen);
    }

    [Fact]
    public async Task HeavyLossSlowsATransferDownButDoesNotStopIt()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var link = this.CreateLink();
        link.DelayMilliseconds = 5;
        using var connection = await this.fixture.NetUnit.NetTerminal.Connect(link.GetNode(Alternative.NetNode.PublicKey), Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);

        link.LossRatio = 0.2;
        await Echo(connection, 100_000, timeout.Token);
        Assert.Equal(2, await connection.GetService<IBasicService>().IncrementInt(1).WaitAsync(timeout.Token));
        link.LossRatio = 0;
        Assert.True(connection.IsOpen);
    }

    [Fact]
    public async Task ATransferResumesAfterTheLinkWasDown()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var link = this.CreateLink();
        link.DelayMilliseconds = 10;
        link.BytesPerSecond = 1_000_000;
        using var connection = await this.fixture.NetUnit.NetTerminal.Connect(link.GetNode(Alternative.NetNode.PublicKey), Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);

        // About 0.6 seconds for each direction without the interruption.
        var transfer = Echo(connection, 600_000, timeout.Token);
        await Task.Delay(200, timeout.Token);
        link.Interrupted = true;
        var sent = connection.SendCount;
        await Task.Delay(1_500, timeout.Token);
        Assert.False(transfer.IsCompleted);
        Assert.InRange(connection.SendCount - sent, 0, 100); // The window stops new genes from going into a dead link, apart from the rest of the window.
        link.Interrupted = false;

        var stopwatch = Stopwatch.StartNew();
        await transfer;
        Assert.InRange(stopwatch.ElapsedMilliseconds, 0, 10_000); // The retransmission interval is limited to a second, so the transfer continues soon.
        Assert.True(connection.IsOpen);
        Assert.Equal(2, await connection.GetService<IBasicService>().IncrementInt(1).WaitAsync(timeout.Token));
    }

    [Fact]
    public async Task ALimitedLinkIsUsedWithoutFloodingIt()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var report = string.Empty;

        // On a loaded machine slow start can end a round trip too late, which loses about 150 datagrams at once. Another transfer is started then.
        // A sender that does not reduce its window loses more than a fifth of the datagrams in each of them.
        for (var i = 0; i < 3; i++)
        {
            using var link = this.CreateLink();
            link.DelayMilliseconds = 10;
            link.BytesPerSecond = 400_000;
            link.QueueMilliseconds = 100;
            using var connection = await this.fixture.NetUnit.NetTerminal.Connect(link.GetNode(Alternative.NetNode.PublicKey), Connection.ConnectMode.NoReuse);
            Assert.NotNull(connection);
            var server = this.FindServerConnection(connection.ConnectionId);
            Assert.NotNull(server);

            // One second for each direction at the rate of the link.
            var stopwatch = Stopwatch.StartNew();
            await Echo(connection, 400_000, timeout.Token);
            Assert.InRange(stopwatch.ElapsedMilliseconds, 1_500, 8_000);
            Assert.True(connection.IsOpen);

            // The window finds the rate of the link: only a small part of the datagrams runs into the full queue, usually 3 to 6 %.
            var received = link.ReceivedFromClient + link.ReceivedFromServer;
            var lost = link.LostFromClient + link.LostFromServer;
            if (lost * 6 <= received)
            {
                return;
            }

            report += $"Lost {lost} of {received}, resent {connection.ResendCount} and {server.ResendCount}.\r\n";
        }

        Assert.Fail(report);
    }

    private static async Task Echo(ClientConnection connection, int length, CancellationToken cancellationToken)
    {
        var block = new byte[length];
        new Random(length).NextBytes(block);
        var response = await connection.SendAndReceive<Memory<byte>, Memory<byte>>(block, 0, cancellationToken);
        Assert.Equal(NetResult.Success, response.Result);
        Assert.True(block.AsSpan().SequenceEqual(response.Value.Span));
    }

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
