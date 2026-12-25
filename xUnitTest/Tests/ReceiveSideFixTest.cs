// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Net;
using System.Reflection;
using Arc.Collections;
using Arc.Crypto;
using Arc.Unit;
using Microsoft.Extensions.DependencyInjection;
using Netsphere;
using Netsphere.Core;
using Netsphere.Packet;
using Xunit;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// Covers the receive side of a connection: a received stream that is read after the connection was closed,
/// a request that arrives again after it has ended, and received streams at the limit of transmissions.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class ReceiveSideFixTest
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private const int RememberedRequests = 4_096; // The ended requests that a server connection remembers.
    private const int Handoffs = 5;

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HandoffLimit = TimeSpan.FromSeconds(3); // A reader that is not resumed looks at its connection once a second.

    private static long lastDataId = 0x5265_6376_5369_6400;

    private readonly NetFixture fixture;

    public ReceiveSideFixTest(NetFixture fixture) => this.fixture = fixture;

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private NetTerminal NetTerminal => this.fixture.NetUnit.NetTerminal;

    #region StreamOfAClosedConnection

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReceivedStreamIsReadToTheEndAfterTheConnectionWasClosed(bool closedByPeer)
    {
        var (terminal, packets, connection) = this.CreateClient(new() { MaxStreamLength = 1_000 }, "10.1.7.1");
        try
        {
            // The server has sent the whole response, and the application has not read it yet.
            var (receiver, stream) = StartStream(connection, 2);
            ReceiveGene(receiver, 0, [1, 2]);

            if (closedByPeer)
            {// A Close frame, for example because the server has nothing more to send.
                terminal.CloseInternal(connection, false);
            }
            else
            {// Nothing has been exchanged for longer than the retention time.
                connection.LastEventMics = Mics.GetSystem() - Mics.FromSeconds(6);
                terminal.Clean();
            }

            Assert.True(connection.IsClosed);
            Assert.False(receiver.IsDisposed);

            // Both sides close an idle connection at about the same time, so the Close frame of the server arrives at a connection that is closed already.
            // The application may also release the connection before it has read the stream. Neither ends the stream.
            terminal.CloseInternal(connection, false);
            connection.Dispose();
            Assert.True(connection.IsClosed);
            Assert.False(receiver.IsDisposed);

            var buffer = new byte[10];
            Assert.Equal((NetResult.Completed, 2), await Read(stream, buffer));
            Assert.Equal(new byte[] { 1, 2 }, buffer[..2]);
            Assert.True(receiver.IsDisposed);
            Assert.Equal(0, connection.ReceiveTransmissionsCount);
        }
        finally
        {
            await Release(terminal, packets);
        }
    }

    [Fact]
    public async Task IncompleteStreamEndsWithClosedAfterItsReceivedDataWasRead()
    {
        var (terminal, packets, connection) = this.CreateClient(new() { MaxStreamLength = 1_000 }, "10.1.7.2");
        try
        {
            var (receiver, stream) = StartStream(connection, 1_000);
            ReceiveGene(receiver, 0, [1]);
            terminal.CloseInternal(connection, false);
            Assert.False(receiver.IsDisposed);

            // The buffer is not filled, and the server sends nothing more.
            var buffer = new byte[10];
            Assert.Equal((NetResult.Closed, 1), await Read(stream, buffer));
            Assert.Equal(1, buffer[0]);
            Assert.True(receiver.IsDisposed);
            Assert.Equal(0, connection.ReceiveTransmissionsCount);
            Assert.Equal((NetResult.Closed, 0), await Read(stream, buffer));
        }
        finally
        {
            await Release(terminal, packets);
        }
    }

    [Fact]
    public async Task ClosingResumesAReaderThatWaitsForMoreDataThanHasArrived()
    {
        var (terminal, packets, connection) = this.CreateClient(new() { MaxStreamLength = 100_000 }, "10.1.7.3");
        try
        {
            var started = Stopwatch.GetTimestamp();
            for (var i = 1u; i <= Handoffs; i++)
            {
                var (receiver, stream) = StartStream(connection, 100_000, i);
                var reading = stream.Receive(new byte[50_000], TestToken);
                ReceiveGene(receiver, 0, [1]);
                Assert.False(reading.IsCompleted); // The reader is resumed when a quarter of the window has arrived.

                // Less than that has arrived, and the reader still gets it.
                terminal.CloseInternal(connection, false);
                Assert.Equal((NetResult.Closed, 1), await reading.WaitAsync(WaitLimit, TestToken));
                Assert.True(receiver.IsDisposed);
                Assert.Same(connection, await terminal.Connect(connection.DestinationNode, Connection.ConnectMode.ReuseOnly));
            }

            // The close resumes the reader. It does not wait for its next look at the connection.
            Assert.True(Stopwatch.GetElapsedTime(started) < HandoffLimit, Stopwatch.GetElapsedTime(started).ToString());
        }
        finally
        {
            await Release(terminal, packets);
        }
    }

    [Fact]
    public async Task IncompleteStreamDoesNotContinueWhenTheConnectionIsOpenedAgain()
    {
        var (terminal, packets, connection) = this.CreateClient(new() { MaxStreamLength = 1_000 }, "10.1.7.10");
        try
        {
            var (receiver, stream) = StartStream(connection, 1_000);
            ReceiveGene(receiver, 0, [1]);
            terminal.CloseInternal(connection, false);

            // Another caller connects to the node, and gets the connection that was closed a moment ago.
            Assert.Same(connection, await terminal.Connect(connection.DestinationNode, Connection.ConnectMode.ReuseOnly));
            Assert.True(connection.IsOpen);
            Assert.False(receiver.IsDisposed);

            // The server released the stream when the connection was closed, so the reader neither waits for the rest nor reports the freed window.
            var buffer = new byte[10];
            Assert.Equal((NetResult.Closed, 1), await Read(stream, buffer));
            Assert.Equal(1, buffer[0]);
            Assert.True(receiver.IsDisposed);
            Assert.Empty(PacketTerminalAccess.GetPackets(packets));
        }
        finally
        {
            await Release(terminal, packets);
        }
    }

    [Fact]
    public async Task IncompleteStreamReportsClosedAlsoAfterItWasReleased()
    {
        var (terminal, packets, connection) = this.CreateClient(new() { MaxStreamLength = 1_000 }, "10.1.7.11");
        try
        {
            var (receiver, stream) = StartStream(connection, 1_000);
            ReceiveGene(receiver, 0, [1]);
            terminal.CloseInternal(connection, false);

            // The reader has consumed everything that had arrived, and does not ask for more at once.
            var buffer = new byte[1];
            Assert.Equal((NetResult.Success, 1), await Read(stream, buffer));
            Assert.False(receiver.IsDisposed);

            // Nothing has arrived for the idle time of a transmission, so the cleaning releases the stream. It ended because of the close, not because of this time.
            receiver.ReceivedOrDisposedMics = Mics.FastSystem - Mics.FromSeconds(8);
            connection.CleanTransmission();
            Assert.True(receiver.IsDisposed);
            Assert.Equal((NetResult.Closed, 0), await Read(stream, buffer));
        }
        finally
        {
            await Release(terminal, packets);
        }
    }

    [Fact]
    public async Task StreamIsNotKeptForAReaderThatHasStopped()
    {
        var (terminal, packets, connection) = this.CreateClient(new() { MaxStreamLength = 1_000 }, "10.1.7.4");
        try
        {
            // The application has abandoned the first stream without canceling it, still reads the second one, and waits for a third response.
            var (abandoned, abandonedStream) = StartStream(connection, 2, 1);
            ReceiveGene(abandoned, 0, [1, 2]);
            abandoned.LastReadMics = Mics.FastSystem - NetConstants.MaxStreamReadStallMics - Mics.FromSeconds(1);
            var (receiver, stream) = StartStream(connection, 2, 2);
            ReceiveGene(receiver, 0, [3, 4]);
            var pending = connection.TryCreateReceiveTransmission(3, null);
            Assert.NotNull(pending);

            // Only the stream that is being read outlives the close.
            terminal.CloseInternal(connection, false);
            Assert.True(abandoned.IsDisposed);
            Assert.False(receiver.IsDisposed);
            Assert.True(pending.IsDisposed);
            Assert.Equal(1, connection.ReceiveTransmissionsCount);
            Assert.Equal((NetResult.Closed, 0), await Read(abandonedStream, new byte[10]));

            var buffer = new byte[10];
            Assert.Equal((NetResult.Completed, 2), await Read(stream, buffer));
            Assert.Equal(new byte[] { 3, 4 }, buffer[..2]);

            // Nothing keeps the closed connection anymore.
            connection.LastEventMics = Mics.GetSystem() - Mics.FromSeconds(11);
            terminal.Clean();
            Assert.True(connection.IsDisposed);
        }
        finally
        {
            await Release(terminal, packets);
        }
    }

    [Fact]
    public async Task ClosedConnectionIsKeptWhileItsStreamIsBeingRead()
    {
        var (terminal, packets, connection) = this.CreateClient(new() { MaxStreamLength = 1_000 }, "10.1.7.5");
        try
        {
            var (receiver, stream) = StartStream(connection, 3);
            ReceiveGene(receiver, 0, [1, 2, 3]);
            terminal.CloseInternal(connection, false);

            // A closed connection is disposed after 10 seconds, which would end the stream.
            connection.LastEventMics = Mics.GetSystem() - Mics.FromSeconds(15);
            connection.ClosedMics = connection.LastEventMics;
            terminal.Clean();
            Assert.True(connection.IsClosed);
            Assert.False(receiver.IsDisposed);

            // The server has released its side by now, so the connection is not opened again.
            Assert.Null(await terminal.Connect(connection.DestinationNode, Connection.ConnectMode.ReuseOnly));
            Assert.True(connection.IsClosed);

            var buffer = new byte[2];
            Assert.Equal((NetResult.Success, 2), await Read(stream, buffer));
            terminal.Clean();
            Assert.True(connection.IsClosed);
            Assert.Equal((NetResult.Completed, 1), await Read(stream, buffer));
            Assert.Equal(3, buffer[0]);

            // The stream has been read.
            terminal.Clean();
            Assert.True(connection.IsDisposed);
        }
        finally
        {
            await Release(terminal, packets);
        }
    }

    [Fact]
    public async Task ClosedConnectionIsReleasedWhenTheReaderOfItsStreamStops()
    {
        var (terminal, packets, connection) = this.CreateClient(new() { MaxStreamLength = 1_000 }, "10.1.7.6");
        try
        {
            var (receiver, stream) = StartStream(connection, 3);
            ReceiveGene(receiver, 0, [1, 2, 3]);
            terminal.CloseInternal(connection, false);
            connection.LastEventMics = Mics.GetSystem() - Mics.FromSeconds(11);
            terminal.Clean();
            Assert.True(connection.IsClosed);

            // The application has abandoned the stream without canceling it.
            receiver.LastReadMics = Mics.FastSystem - NetConstants.MaxStreamReadStallMics - Mics.FromSeconds(1);
            terminal.Clean();
            Assert.True(connection.IsDisposed);
            Assert.True(receiver.IsDisposed);
            Assert.Equal((NetResult.Closed, 0), await Read(stream, new byte[10]));
        }
        finally
        {
            await Release(terminal, packets);
        }
    }

    [Fact]
    public async Task ClosedConnectionIsOpenedAgainOnlyWhileTheServerKeepsIt()
    {
        var (terminal, packets, connection) = this.CreateClient(new(), "10.1.7.7");
        try
        {
            terminal.CloseInternal(connection, false);
            connection.ClosedMics = Mics.FastSystem - Mics.FromSeconds(5);
            Assert.Same(connection, await terminal.Connect(connection.DestinationNode, Connection.ConnectMode.ReuseOnly));
            Assert.True(connection.IsOpen);

            // The server disposes a closed connection after 10 seconds. The client can keep it longer, for example for a stream that is being read.
            terminal.CloseInternal(connection, false);
            connection.ClosedMics = Mics.FastSystem - Mics.FromSeconds(15);
            Assert.Null(await terminal.Connect(connection.DestinationNode, Connection.ConnectMode.ReuseOnly));
            Assert.True(connection.IsClosed);
        }
        finally
        {
            await Release(terminal, packets);
        }
    }

    [Fact]
    public async Task ClosedConnectionDoesNotReportTheFreedWindow()
    {
        var (terminal, packets, connection) = this.CreateClient(new() { MaxStreamLength = 1_000 }, "10.1.7.8");
        try
        {
            // The window of this short stream holds two genes, so the reader reports the space of every gene that it has consumed.
            var (receiver, stream) = StartStream(connection, 100);
            ReceiveGene(receiver, 0, [1]);
            ReceiveGene(receiver, 1, [2]);
            var buffer = new byte[1];
            Assert.Equal((NetResult.Success, 1), await Read(stream, buffer));
            Assert.Single(PacketTerminalAccess.GetPackets(packets)); // The window, as a KnockResponse frame.

            ReceiveGene(receiver, 2, [3]);
            terminal.CloseInternal(connection, false);

            // A packet of this side would open the closed connection of the server again.
            Assert.Equal((NetResult.Success, 1), await Read(stream, buffer));
            Assert.Equal(2, buffer[0]);
            Assert.Equal((NetResult.Success, 1), await Read(stream, buffer));
            Assert.Equal(3, buffer[0]);
            Assert.Equal((NetResult.Closed, 0), await Read(stream, buffer));
            Assert.Single(PacketTerminalAccess.GetPackets(packets));
        }
        finally
        {
            await Release(terminal, packets);
        }
    }

    [Fact]
    public async Task ServerDoesNotKeepAStreamOfAClosedConnection()
    {// The service method could not respond anymore.
        var (terminal, packets, client) = this.CreateClient(new() { MaxStreamLength = 1_000 }, "10.1.7.9");
        try
        {
            var server = new ServerConnection(client);
            var servers = GetField<ServerConnection.GoshujinClass>(terminal, "serverConnections");
            using (servers.LockObject.EnterScope())
            {
                server.Goshujin = servers;
            }

            // Each side has received a part of a stream that it has not read yet.
            var (kept, _) = StartStream(client, 1_000);
            ReceiveGene(kept, 0, [1]);
            var receiver = AddUnreadStream(server, 1);

            // The client keeps its stream: the reader needs nothing more from the peer.
            terminal.CloseInternal(client, false);
            Assert.True(client.IsClosed);
            Assert.False(kept.IsDisposed);

            terminal.CloseInternal(server, false);
            Assert.True(server.IsClosed);
            Assert.True(receiver.IsDisposed);
            Assert.Equal(0, server.ReceiveTransmissionsCount);
        }
        finally
        {
            await Release(terminal, packets);
        }
    }

    [Fact]
    public async Task ConnectionThatIsNotRegisteredReleasesEveryStream()
    {// No terminal cleans such a connection, so nothing would release a stream that is never read.
        var (terminal, packets, registered) = this.CreateClient(new() { MaxStreamLength = 1_000 }, "10.1.7.12");
        using var connection = this.CreateConnection(new() { MaxStreamLength = 1_000 }, packets, terminal, "10.1.7.13");
        try
        {
            var (kept, _) = StartStream(registered, 2);
            ReceiveGene(kept, 0, [1, 2]);
            var (receiver, stream) = StartStream(connection, 2);
            ReceiveGene(receiver, 0, [1, 2]);

            // The terminal closes only the connection that it has registered, and that connection keeps its stream. The transmissions of the other one are released at once.
            terminal.CloseInternal(registered, false);
            terminal.CloseInternal(connection, false);
            Assert.True(registered.IsClosed);
            Assert.False(kept.IsDisposed);
            Assert.True(connection.IsOpen);
            Assert.True(receiver.IsDisposed);
            Assert.Equal((NetResult.Closed, 0), await Read(stream, new byte[10]));
        }
        finally
        {
            connection.CloseAllTransmission();
            await Release(terminal, packets);
        }
    }

    [Fact]
    public async Task DownloadIsReadToTheEndAfterTheConnectionWasClosed()
    {
        const int Length = 100_000; // Less than the receive window, so the server sends all of it although nothing is read.
        var connection = await this.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);
        var stream = await connection.GetService<IStreamService>().Get("test", Length).WaitAsync(WaitLimit, TestToken);
        Assert.NotNull(stream);

        var genes = NetHelper.CalculateGene(Length).NumberOfGenes;
        var started = Stopwatch.GetTimestamp();
        while (stream.ReceiveTransmission.SuccessiveReceivedPosition < genes)
        {
            Assert.True(Stopwatch.GetElapsedTime(started) < WaitLimit, $"{stream.ReceiveTransmission.SuccessiveReceivedPosition} of {genes} genes");
            await Task.Delay(10, TestToken);
        }

        connection.Dispose();
        Assert.True(connection.IsClosed);

        var buffer = new byte[Length + 1];
        var total = 0;
        NetResult result;
        do
        {
            (result, var written) = await Read(stream, buffer.AsMemory(total, Math.Min(30_000, buffer.Length - total)));
            total += written;
        }
        while (result == NetResult.Success);

        Assert.Equal(NetResult.Completed, result);
        Assert.Equal(Length, total);
        Assert.Equal(stream.DataId, FarmHash.Hash64(buffer.AsSpan(0, Length)));
    }

    #endregion

    #region RequestThatArrivesAgain

    [Fact]
    public void CopyOfAnEndedRequestIsNeitherHandledNorAcknowledged()
    {
        var responder = this.RegisterResponder();
        var packets = this.CreatePacketTerminal();
        using var client = this.CreateConnection(new(), packets);
        using var server = new ServerConnection(client);
        try
        {
            ReceiveFirstGene(server, 7, 1, responder.DataId);
            Assert.Equal(1, responder.Count);
            Assert.Single(PacketTerminalAccess.GetPackets(packets)); // Acknowledged at once.

            // The client can no longer resend the request, so the server releases the record that answers it.
            ReleaseRecords(server);
            Assert.Null(FindRecord(server, 7));

            // The packets carry no counter, so a copy of the datagram is as valid as the datagram was.
            ReceiveFirstGene(server, 7, 1, responder.DataId);
            Assert.Equal(1, responder.Count);
            Assert.Null(FindRecord(server, 7));
            Assert.Equal(0, server.ReceiveTransmissionsCount);
            Assert.Single(PacketTerminalAccess.GetPackets(packets));
            Assert.Null(server.AckQueue);

            // Another request is handled.
            ReceiveFirstGene(server, 8, 1, responder.DataId);
            Assert.Equal(2, responder.Count);
        }
        finally
        {
            server.CloseAllTransmission();
            packets.Stop();
        }
    }

    [Fact]
    public void EndedRequestIsRememberedUntilManyOthersHaveEnded()
    {// The memory is limited, and the oldest id is replaced: this is not a protection against replay.
        var responder = this.RegisterResponder();
        var packets = this.CreatePacketTerminal();
        using var client = this.CreateConnection(new() { MaxTransmissions = 16 }, packets); // Acknowledgements are collected instead of being sent at once.
        using var server = new ServerConnection(client);
        try
        {
            for (var i = 1u; i <= RememberedRequests; i++)
            {
                ReceiveFirstGene(server, i, 1, responder.DataId);
            }

            ReleaseRecords(server);
            Assert.Equal(RememberedRequests, responder.Count);

            // All of them are remembered. The first id is the oldest one.
            for (var i = 1u; i <= RememberedRequests; i++)
            {
                ReceiveFirstGene(server, i, 1, responder.DataId);
            }

            Assert.Equal(RememberedRequests, responder.Count);
            Assert.Equal(0, server.ReceiveTransmissionsCount);

            // One more ended request replaces it.
            ReceiveFirstGene(server, RememberedRequests + 1, 1, responder.DataId);
            ReleaseRecords(server);
            Assert.Equal(RememberedRequests + 1, responder.Count);
            ReceiveFirstGene(server, 2, 1, responder.DataId);
            Assert.Equal(RememberedRequests + 1, responder.Count);
            ReceiveFirstGene(server, 1, 1, responder.DataId);
            Assert.Equal(RememberedRequests + 2, responder.Count);
        }
        finally
        {
            server.CloseAllTransmission();
            packets.Stop();
        }
    }

    [Fact]
    public void RequestThatWasNotCompletedIsNotRemembered()
    {// A slow client may still send the request, so its id must stay usable.
        var responder = this.RegisterResponder();
        var packets = this.CreatePacketTerminal();
        using var client = this.CreateConnection(new(), packets);
        using var server = new ServerConnection(client);
        try
        {
            // One request is complete, and only the first gene of the other one has arrived.
            ReceiveFirstGene(server, 6, 1, responder.DataId);
            Assert.Equal(1, responder.Count);
            ReceiveFirstGene(server, 7, 5, responder.DataId);
            var receiver = FindRecord(server, 7);
            Assert.NotNull(receiver);
            Assert.False(receiver.IsDisposed);

            // No further gene arrives in time, and the client can no longer resend the complete request.
            receiver.ReceivedOrDisposedMics = Mics.FastSystem - Mics.FromSeconds(8);
            ReleaseRecords(server);
            Assert.Equal(NetResult.Timeout, receiver.Result);
            Assert.Null(FindRecord(server, 6));
            Assert.Null(FindRecord(server, 7));

            // Only the complete request has ended: a copy of it is not handled again, and the client can still send the other one.
            ReceiveFirstGene(server, 6, 1, responder.DataId);
            Assert.Equal(1, responder.Count);
            ReceiveFirstGene(server, 7, 1, responder.DataId);
            Assert.Equal(2, responder.Count);
            Assert.Equal(1, GetEndedRequestCount(server)); // The id of the complete request.
        }
        finally
        {
            server.CloseAllTransmission();
            packets.Stop();
        }
    }

    [Fact]
    public void GeneOfAnEndedRequestIsNotKeptForItsFirstGene()
    {
        var responder = this.RegisterResponder();
        var packets = this.CreatePacketTerminal();
        using var client = this.CreateConnection(new(), packets);
        using var server = new ServerConnection(client);
        try
        {
            ReceiveFirstGene(server, 7, 1, responder.DataId);
            ReleaseRecords(server);

            // A copy of a following gene: the first gene would be ignored, so nothing waits for it.
            ReceiveFollowingGene(server, 7, 1, 1);
            Assert.Equal(0, GetEarlyGeneCount(server));

            // The first gene of a request that has not started may have been overtaken.
            ReceiveFollowingGene(server, 8, 1, 1);
            Assert.Equal(1, GetEarlyGeneCount(server));
        }
        finally
        {
            server.CloseAllTransmission();
            packets.Stop();
        }
    }

    [Fact]
    public void ClientDoesNotRememberEndedResponses()
    {// A client receives a response only for a request that it has sent, so the id of an ended response can be used again.
        var packets = this.CreatePacketTerminal();
        using var connection = this.CreateConnection(new(), packets);
        try
        {
            using var first = connection.TryCreateReceiveTransmission(7, null);
            Assert.NotNull(first);
            ReceiveFirstGene(connection, 7, 1, 0);
            Assert.Equal(NetResult.Success, first.Result);
            ReleaseRecords(connection);
            Assert.Null(FindRecord(connection, 7));

            using var second = connection.TryCreateReceiveTransmission(7, null);
            Assert.NotNull(second);
            ReceiveFirstGene(connection, 7, 1, 0);
            Assert.Equal(NetResult.Success, second.Result);
            Assert.Equal(0, GetEndedRequestCount(connection)); // Only a server keeps the ids of ended requests.
        }
        finally
        {
            connection.CloseAllTransmission();
            packets.Stop();
        }
    }

    #endregion

    #region LimitOfTransmissions

    [Fact]
    public void StreamsThatWaitForTheirReadersDoNotKeepRequestsOut()
    {
        var packets = this.CreatePacketTerminal();
        using var client = this.CreateConnection(new() { MaxTransmissions = 3, MaxStreamLength = 1_000, TransmissionTimeout = TimeSpan.FromSeconds(30) }, packets);
        using var server = new ServerConnection(client);
        try
        {
            // The client has sent three streams completely and released them. The service methods have not read them yet.
            AddUnreadStream(server, 1);
            AddUnreadStream(server, 2);
            AddUnreadStream(server, 3);

            // The client starts as many requests as it may execute at the same time.
            ReceiveFirstGene(server, 4, 5, 0);
            ReceiveFirstGene(server, 5, 5, 0);
            ReceiveFirstGene(server, 6, 5, 0);
            Assert.Equal([1u, 2u, 3u, 4u, 5u, 6u], GetReceivers(server).Select(x => x.TransmissionId));

            // A client that keeps its limit does not send another one.
            ReceiveFirstGene(server, 7, 5, 0);
            Assert.Equal(6, server.ReceiveTransmissionsCount);
            Assert.Null(FindRecord(server, 7));
        }
        finally
        {
            server.CloseAllTransmission();
            packets.Stop();
        }
    }

    [Fact]
    public void StreamsThatWaitForTheirReadersAreLimitedToo()
    {// A client that sends streams faster than the service methods read them must not fill the memory.
        var packets = this.CreatePacketTerminal();
        using var client = this.CreateConnection(new() { MaxTransmissions = 3, MaxStreamLength = 1_000, TransmissionTimeout = TimeSpan.FromSeconds(30) }, packets);
        using var server = new ServerConnection(client);
        try
        {
            for (var i = 1u; i <= 6; i++)
            {
                AddUnreadStream(server, i);
            }

            ReceiveFirstGene(server, 7, 5, 0);
            Assert.Equal(6, server.ReceiveTransmissionsCount);
            Assert.Null(FindRecord(server, 7));

            // A service method has read its stream.
            GetReceivers(server)[0].Dispose();
            ReceiveFirstGene(server, 7, 5, 0);
            Assert.Equal(6, server.ReceiveTransmissionsCount);
            Assert.NotNull(FindRecord(server, 7));
        }
        finally
        {
            server.CloseAllTransmission();
            packets.Stop();
        }
    }

    [Fact]
    public void SlowRequestIsKeptBesideStreamsThatWaitForTheirReaders()
    {
        var packets = this.CreatePacketTerminal();
        using var client = this.CreateConnection(new() { MaxTransmissions = 3, MaxStreamLength = 1_000, TransmissionTimeout = TimeSpan.FromSeconds(30) }, packets);
        using var server = new ServerConnection(client);
        try
        {
            ReceiveFirstGene(server, 1, 5, 0);
            AddUnreadStream(server, 2);
            AddUnreadStream(server, 3);
            var block = GetReceivers(server)[0];
            block.ReceivedOrDisposedMics = Mics.FastSystem - Mics.FromSeconds(8); // Its next gene is late, but within the timeout.

            // The client executes two requests now, which is less than its limit. It has not abandoned the first one.
            ReceiveFirstGene(server, 4, 5, 0);
            Assert.False(block.IsDisposed);
            Assert.Equal([1u, 2u, 3u, 4u], GetReceivers(server).Select(x => x.TransmissionId));
        }
        finally
        {
            server.CloseAllTransmission();
            packets.Stop();
        }
    }

    [Fact]
    public void OnlyOneIdleRequestMakesRoomForANewRequest()
    {
        var packets = this.CreatePacketTerminal();
        using var client = this.CreateConnection(new() { MaxTransmissions = 3, MaxStreamLength = 1_000, TransmissionTimeout = TimeSpan.FromSeconds(30) }, packets);
        using var server = new ServerConnection(client);
        try
        {
            AddUnreadStream(server, 1);
            AddUnreadStream(server, 2);
            ReceiveFirstGene(server, 3, 5, 0);
            ReceiveFirstGene(server, 4, 5, 0);
            ReceiveFirstGene(server, 5, 5, 0);
            var receivers = GetReceivers(server);
            Assert.Equal([1u, 2u, 3u, 4u, 5u], receivers.Select(x => x.TransmissionId));

            // Nothing has arrived for two of the requests for a while, but less than the timeout. The list stays ordered by this time.
            var currentMics = Mics.FastSystem;
            receivers[0].ReceivedOrDisposedMics = currentMics - Mics.FromSeconds(10);
            receivers[1].ReceivedOrDisposedMics = currentMics - Mics.FromSeconds(9);
            receivers[2].ReceivedOrDisposedMics = currentMics - Mics.FromSeconds(8);
            receivers[3].ReceivedOrDisposedMics = currentMics - Mics.FromSeconds(7);

            // The client keeps its limit, so it has abandoned one of its requests. There is still room for another one.
            ReceiveFirstGene(server, 6, 5, 0);
            Assert.Equal([1u, 2u, 3u, 4u, 5u, 6u], GetReceivers(server).Select(x => x.TransmissionId));

            // The maximum: only the one that has been idle the longest makes room. The other one may be slow.
            ReceiveFirstGene(server, 7, 5, 0);
            Assert.Equal(NetResult.Timeout, receivers[2].Result);
            Assert.False(receivers[3].IsDisposed);
            Assert.Equal([1u, 2u, 4u, 5u, 6u, 7u], GetReceivers(server).Select(x => x.TransmissionId));
        }
        finally
        {
            server.CloseAllTransmission();
            packets.Stop();
        }
    }

    [Fact]
    public void AnAbandonedBlockMakesRoomSoon()
    {// An application that cancels its requests again and again must not wait for the timeout of the server.
        var packets = this.CreatePacketTerminal();
        using var client = this.CreateConnection(new() { MaxTransmissions = 2, MaxStreamLength = 1_000, TransmissionTimeout = TimeSpan.FromSeconds(30) }, packets);
        using var server = new ServerConnection(client);
        try
        {
            AddStream(server, 1);
            ReceiveFirstGene(server, 2, 5, 0);
            ReceiveFirstGene(server, 3, 5, 0);
            ReceiveFirstGene(server, 4, 5, 0);
            var receivers = GetReceivers(server);
            Assert.Equal([1u, 2u, 3u, 4u], receivers.Select(x => x.TransmissionId));

            // The blocks may still be in progress: a lost gene is sent again after a second at the latest.
            var currentMics = Mics.FastSystem;
            receivers[0].ReceivedOrDisposedMics = currentMics - Mics.FromSeconds(10);
            receivers[1].ReceivedOrDisposedMics = currentMics - Mics.FromMilliseconds(1_500);
            ReceiveFirstGene(server, 5, 5, 0);
            Assert.Equal([1u, 2u, 3u, 4u], GetReceivers(server).Select(x => x.TransmissionId));

            // The block that has been idle the longest makes room. The stream may pause, also for a longer time.
            receivers[1].ReceivedOrDisposedMics = currentMics - Mics.FromSeconds(3);
            receivers[2].ReceivedOrDisposedMics = currentMics - Mics.FromMilliseconds(2_500);
            ReceiveFirstGene(server, 5, 5, 0);
            Assert.Equal(NetResult.Timeout, receivers[1].Result);
            Assert.Equal([1u, 3u, 4u, 5u], GetReceivers(server).Select(x => x.TransmissionId));
        }
        finally
        {
            server.CloseAllTransmission();
            packets.Stop();
        }
    }

    [Fact]
    public void APausedStreamIsKeptBesideAnAbandonedBlock()
    {
        var packets = this.CreatePacketTerminal();
        using var client = this.CreateConnection(new() { MaxTransmissions = 3, MaxStreamLength = 1_000, TransmissionTimeout = TimeSpan.FromSeconds(30) }, packets);
        using var server = new ServerConnection(client);
        try
        {
            AddStream(server, 1);
            ReceiveFirstGene(server, 2, 5, 0); // The client abandons this block.
            ReceiveFirstGene(server, 3, 5, 0);
            var stream = GetReceivers(server)[0];
            stream.ReceivedOrDisposedMics = Mics.FastSystem - Mics.FromSeconds(8); // The client pauses, but for less than the timeout.

            // There is room for the abandoned block, so nothing is released.
            ReceiveFirstGene(server, 4, 5, 0);
            Assert.False(stream.IsDisposed);
            Assert.Equal([1u, 2u, 3u, 4u], GetReceivers(server).Select(x => x.TransmissionId));

            // The maximum number is reached. An idle block makes room before the stream.
            ReceiveFirstGene(server, 5, 5, 0);
            ReceiveFirstGene(server, 6, 5, 0);
            GetReceivers(server)[1].ReceivedOrDisposedMics = Mics.FastSystem - Mics.FromSeconds(3);
            ReceiveFirstGene(server, 7, 5, 0);
            Assert.False(stream.IsDisposed);
            Assert.Equal([1u, 3u, 4u, 5u, 6u, 7u], GetReceivers(server).Select(x => x.TransmissionId));
        }
        finally
        {
            server.CloseAllTransmission();
            packets.Stop();
        }
    }

    [Fact]
    public void AnAbandonedUploadMakesRoom()
    {
        var packets = this.CreatePacketTerminal();
        using var client = this.CreateConnection(new() { MaxTransmissions = 2, MaxStreamLength = 1_000, TransmissionTimeout = TimeSpan.FromSeconds(30) }, packets);
        using var server = new ServerConnection(client);
        try
        {
            AddUnreadStream(server, 1);
            AddStream(server, 2);
            AddStream(server, 3);
            ReceiveFirstGene(server, 4, 5, 0);
            var receivers = GetReceivers(server);
            Assert.Equal([1u, 2u, 3u, 4u], receivers.Select(x => x.TransmissionId));

            // The client has abandoned one of the two uploads, because the block is in progress. They may pause, so the server waits for a while.
            var currentMics = Mics.FastSystem;
            receivers[0].ReceivedOrDisposedMics = currentMics - Mics.FromSeconds(4);
            receivers[1].ReceivedOrDisposedMics = currentMics - Mics.FromSeconds(4);
            receivers[2].ReceivedOrDisposedMics = currentMics - Mics.FromSeconds(3);
            ReceiveFirstGene(server, 5, 5, 0);
            Assert.Equal([1u, 2u, 3u, 4u], GetReceivers(server).Select(x => x.TransmissionId));

            receivers[0].ReceivedOrDisposedMics = currentMics - Mics.FromSeconds(8);
            receivers[1].ReceivedOrDisposedMics = currentMics - Mics.FromSeconds(7);
            receivers[2].ReceivedOrDisposedMics = currentMics - Mics.FromSeconds(6);
            ReceiveFirstGene(server, 5, 5, 0);
            Assert.Equal(NetResult.Timeout, receivers[1].Result);
            Assert.Equal([3u, 4u, 1u, 5u], GetReceivers(server).Select(x => x.TransmissionId)); // The unread stream has been checked, and is checked again later.
        }
        finally
        {
            server.CloseAllTransmission();
            packets.Stop();
        }
    }

    [Fact]
    public void ASlowBlockDoesNotMakeRoomForTheStreamsThatWaitForTheirReaders()
    {
        var packets = this.CreatePacketTerminal();
        using var client = this.CreateConnection(new() { MaxTransmissions = 2, MaxStreamLength = 1_000, TransmissionTimeout = TimeSpan.FromSeconds(30) }, packets);
        using var server = new ServerConnection(client);
        try
        {
            ReceiveFirstGene(server, 1, 5, 0);
            AddUnreadStream(server, 2);
            AddUnreadStream(server, 3);
            AddUnreadStream(server, 4);
            GetReceivers(server)[0].ReceivedOrDisposedMics = Mics.FastSystem - Mics.FromSeconds(4);

            // The client executes one request, and it may start another one. It has not abandoned the first one.
            ReceiveFirstGene(server, 5, 5, 0);
            Assert.Equal([1u, 2u, 3u, 4u], GetReceivers(server).Select(x => x.TransmissionId));
        }
        finally
        {
            server.CloseAllTransmission();
            packets.Stop();
        }
    }

    #endregion

    private static T GetField<T>(object target, string name)
    {
        for (var type = target.GetType(); type is not null; type = type.BaseType)
        {
            if (type.GetField(name, PrivateInstance) is { } field)
            {
                return (T)field.GetValue(target)!;
            }
        }

        throw new MissingFieldException(target.GetType().FullName, name);
    }

    private static int GetEarlyGeneCount(Connection connection)
        => GetField<int>(connection, "earlyGeneCount");

    private static int GetEndedRequestCount(Connection connection)
        => GetField<int>(connection, "endedRequestCount"); // The ids of ended requests that the connection remembers.

    private static ReceiveTransmission? FindRecord(Connection connection, uint transmissionId)
    {
        var receivers = GetField<ReceiveTransmission.GoshujinClass>(connection, "receiveTransmissions");
        using (receivers.LockObject.EnterScope())
        {
            return receivers.TransmissionIdChain.FindFirst(transmissionId);
        }
    }

    private static List<ReceiveTransmission> GetReceivers(Connection connection)
    {// The transmissions that are being received, from the one that was received first.
        var list = new List<ReceiveTransmission>();
        foreach (var x in GetField<UnorderedLinkedList<ReceiveTransmission>>(connection, "receiveReceivedList"))
        {
            list.Add(x);
        }

        return list;
    }

    private static List<ReceiveTransmission> GetDisposedRecords(Connection connection)
    {// The records of ended transmissions, from the record that is released first.
        var list = new List<ReceiveTransmission>();
        foreach (var x in GetField<UnorderedLinkedList<ReceiveTransmission>>(connection, "receiveDisposedList"))
        {
            list.Add(x);
        }

        return list;
    }

    private static void ReleaseRecords(Connection connection)
    {// The peer can no longer resend the transmissions that have ended.
        foreach (var x in GetDisposedRecords(connection))
        {
            x.ReceivedOrDisposedMics = Mics.FastSystem - Mics.FromSeconds(8);
        }

        connection.CleanTransmission();
        Assert.Empty(GetDisposedRecords(connection));
    }

    private static (ReceiveTransmission Receiver, ReceiveStream Stream) StartStream(ClientConnection connection, long maxLength, uint transmissionId = 1)
    {// A response stream as the application gets it: the receiver is registered, and the stream reads from it.
        var receiver = connection.TryCreateReceiveTransmission(transmissionId, null);
        Assert.NotNull(receiver);
        receiver.SetState_ReceivingStream(maxLength);
        Assert.Equal(NetTransmissionMode.Stream, receiver.Mode);
        return (receiver, new ReceiveStream(receiver, 0, maxLength));
    }

    private static Task<(NetResult Result, int Written)> Read(ReceiveStream stream, Memory<byte> buffer)
    {// The peer sends nothing more to the streams of these tests, so a reader that waits for it would never return. The test fails instead.
        return stream.Receive(buffer, TestToken).WaitAsync(WaitLimit, TestToken);
    }

    private static ReceiveTransmission AddUnreadStream(ServerConnection connection, uint transmissionId)
    {
        var transmission = AddStream(connection, transmissionId);
        ReceiveGene(transmission, 0, [1]);
        Assert.True(transmission.IsHeldByReader);
        return transmission;
    }

    private static ReceiveTransmission AddStream(ServerConnection connection, uint transmissionId)
    {// A stream request as the first gene registers it, but without a service method that reads it.
        var receivers = GetField<ReceiveTransmission.GoshujinClass>(connection, "receiveTransmissions");
        var received = GetField<UnorderedLinkedList<ReceiveTransmission>>(connection, "receiveReceivedList");
        var transmission = new ReceiveTransmission(connection, transmissionId, null, null);
        transmission.SetState_ReceivingStream(1_000);
        Assert.Equal(NetTransmissionMode.Stream, transmission.Mode);
        using (receivers.LockObject.EnterScope())
        {
            transmission.Goshujin = receivers;
            transmission.ReceivedOrDisposedMics = Mics.FastSystem;
            transmission.ReceivedOrDisposedNode = received.AddLast(transmission);
        }

        return transmission;
    }

    private static void ReceiveGene(ReceiveTransmission receiver, int position, ReadOnlySpan<byte> data)
    {// A gene of a stream. The first one starts with the data kind and the data id.
        var length = (position == 0 ? 12 : 0) + data.Length;
        var packet = BytePool.Default.Rent(length).AsMemory(0, length);
        packet.Span.Clear();
        data.CopyTo(packet.Span.Slice(length - data.Length));
        receiver.ProcessReceive_Gene(DataControl.Valid, position, packet);
        packet.Return();
    }

    private static void ReceiveFirstGene(Connection connection, uint transmissionId, int totalGenes, ulong dataId)
    {// The first packet of a block. A block of one gene is complete with it.
        var length = FirstGeneFrame.LengthExcludingFrameType + (totalGenes == 1 ? 1 : FirstGeneFrame.MaxGeneLength);
        var packet = BytePool.Default.Rent(length).AsMemory(0, length);
        packet.Span.Clear();
        BitConverter.TryWriteBytes(packet.Span.Slice(2), transmissionId);
        BitConverter.TryWriteBytes(packet.Span.Slice(6), (ushort)DataControl.Valid);
        BitConverter.TryWriteBytes(packet.Span.Slice(12), totalGenes);
        BitConverter.TryWriteBytes(packet.Span.Slice(20), dataId); // DataKind 0 (block) precedes it.
        connection.ProcessReceive_FirstGene(packet);
        packet.Return();
    }

    private static void ReceiveFollowingGene(Connection connection, uint transmissionId, int position, int payloadLength)
    {
        var length = FollowingGeneFrame.LengthExcludingFrameType + payloadLength;
        var packet = BytePool.Default.Rent(length).AsMemory(0, length);
        packet.Span.Clear();
        BitConverter.TryWriteBytes(packet.Span, transmissionId);
        BitConverter.TryWriteBytes(packet.Span.Slice(4), (ushort)DataControl.Valid);
        BitConverter.TryWriteBytes(packet.Span.Slice(6), position);
        connection.ProcessReceive_FollowingGene(packet);
        packet.Return();
    }

    private static async Task Release(ConnectionTerminal terminal, PacketTerminal packets)
    {
        await terminal.Terminate(TestToken);
        packets.Stop();
    }

    private CountingResponder RegisterResponder()
    {// A registered responder cannot be replaced, so each test uses its own id.
        var responder = new CountingResponder((ulong)Interlocked.Increment(ref lastDataId));
        this.fixture.NetUnit.Responders.Register(responder);
        return responder;
    }

    private PacketTerminal CreatePacketTerminal()
    {// Nothing sends its packets, so the frames of a connection can be counted.
        return new(this.fixture.NetUnit.NetBase, this.NetTerminal, this.fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>().RootLogService.GetLogger<PacketTerminal>());
    }

    private ClientConnection CreateConnection(ConnectionAgreement agreement, PacketTerminal packets, ConnectionTerminal? connectionTerminal = null, string ipAddress = "10.1.7.100")
    {// The connection belongs to a terminal that does not run, so nothing cleans it or sends its queued acknowledgements meanwhile.
        connectionTerminal ??= new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, this.NetTerminal);
        var address = new NetAddress(IPAddress.Parse(ipAddress), 12345); // Nothing answers at these addresses, and nothing is sent to them.
        Assert.True(this.NetTerminal.NetStats.TryCreateEndpoint(ref address, EndpointResolution.PreferIpv6, out var endpoint));
        var connection = new ClientConnection(packets, connectionTerminal, 1, new NetNode(address, Alternative.PublicKey), endpoint);
        connection.Initialize(agreement, new byte[Connection.EmbryoSize]);
        return connection;
    }

    private (ConnectionTerminal Terminal, PacketTerminal Packets, ClientConnection Connection) CreateClient(ConnectionAgreement agreement, string ipAddress)
    {// A connection that its terminal closes and disposes, as one that Connect() has returned.
        var terminal = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, this.NetTerminal);
        var packets = this.CreatePacketTerminal();
        var connection = this.CreateConnection(agreement, packets, terminal, ipAddress);
        var connections = GetField<ClientConnection.GoshujinClass>(terminal, "clientConnections");
        using (connections.LockObject.EnterScope())
        {
            connection.IncrementOpenCount();
            connection.Goshujin = connections;
        }

        return (terminal, packets, connection);
    }

    private sealed class CountingResponder : INetResponder
    {
        private int count;

        public CountingResponder(ulong dataId) => this.DataId = dataId;

        public ulong DataId { get; }

        public int Count => Volatile.Read(ref this.count);

        public void Respond(TransmissionContext transmissionContext)
        {// No response: the test only counts how often the request is handled.
            Interlocked.Increment(ref this.count);
            transmissionContext.Return();
        }
    }
}
