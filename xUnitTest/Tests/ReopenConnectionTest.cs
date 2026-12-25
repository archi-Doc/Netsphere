// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Net;
using System.Reflection;
using Arc.Collections;
using Arc.Unit;
using Microsoft.Extensions.DependencyInjection;
using Netsphere;
using Netsphere.Core;
using Netsphere.Packet;
using Netsphere.Relay;
using Netsphere.Responder;
using Xunit;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// An application that connects for each group of operations opens the same connection again just after it has closed it.
/// The close frame and the next request then leave at the same time, and the network can deliver them in any order.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class ReopenConnectionTest
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20); // A lost request would wait for the timeout of the fixture, which is much longer.

    private readonly NetFixture fixture;

    public ReopenConnectionTest(NetFixture fixture)
    {
        this.fixture = fixture;
        fixture.NetUnit.Services.EnableNetService<IReopenTestService>();
        fixture.NetUnit.Responders.Register(MemoryResponder.Instance);
    }

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    private NetTerminal NetTerminal => this.fixture.NetUnit.NetTerminal;

    #region Network

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheFirstRequestAfterReopeningIsNotLost(bool bidirectional)
    {
        const int Rounds = 40; // Without the id in the close frame, about every fourth request was lost.

        using var link = new NetworkLink(new IPEndPoint(IPAddress.Loopback, Alternative.Port)) { DelayMilliseconds = 3, };
        var node = link.GetNode(Alternative.NetNode.PublicKey);
        ClientConnection? first = default;
        for (var i = 0; i < Rounds; i++)
        {
            using var connection = await this.NetTerminal.Connect(node);
            Assert.NotNull(connection);
            first ??= connection;
            Assert.Same(first, connection);
            link.JitterMilliseconds = 3; // After the handshake.

            var service = connection.GetService<IReopenTestService>();
            if (bidirectional)
            {// Both sides are closed, each by its own frame.
                connection.PrepareBidirectionalConnection().GetContext().EnableNetService<IReopenTestService>();
                Assert.Equal(i + 1, await service.IncrementAtTheClient(i).WaitAsync(Limit, CancellationToken));
            }
            else
            {
                Assert.Equal(i + 1, await service.Increment(i).WaitAsync(Limit, CancellationToken));
            }
        }
    }

    [Fact]
    public async Task TheAcknowledgementsAfterTheClosingDoNotOpenTheConnectionAgain()
    {// The acknowledgement of a block is sent with a delay, and once more after another one. The application has closed the connection by then.
        var block = new byte[100_000];
        ServerConnection? server;
        using (var connection = await this.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse))
        {
            Assert.NotNull(connection);
            server = this.FindServerConnection(connection.ConnectionId);
            Assert.NotNull(server);
            var response = await connection.SendAndReceive<Memory<byte>, Memory<byte>>(block, 0, CancellationToken).WaitAsync(Limit, CancellationToken);
            Assert.Equal(NetResult.Success, response.Result);
            Assert.Equal(block.Length, response.Value.Length);
        }

        await WaitUntil(() => server.IsClosed);
        for (var i = 0; i < 10; i++)
        {
            await Task.Delay(10, CancellationToken);
            Assert.True(server.IsClosed);
        }
    }

    #endregion

    #region Frames

    [Fact]
    public async Task ALateCloseFrameEndsOnlyTheEarlierRequests()
    {
        using var client = await this.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(client);
        var server = this.FindServerConnection(client.ConnectionId);
        Assert.NotNull(server);

        // Two uploads are in progress. The connection was closed after the first one, and opened again for the second one.
        var service = client.GetService<IReopenTestService>();
        var data = Enumerable.Range(0, 100).Select(x => (byte)x).ToArray();
        var canceled = await service.UploadAndGetSum(data.Length).WaitAsync(Limit, CancellationToken);
        Assert.NotNull(canceled);
        Assert.Equal(NetResult.Success, await canceled.Send(data.AsMemory(0, 10), CancellationToken));
        await WaitUntil(() => GetReceivers(server).Length == 1);
        var receiver = GetReceivers(server)[0];
        var stream = await service.UploadAndGetSum(data.Length).WaitAsync(Limit, CancellationToken);
        Assert.NotNull(stream);
        Assert.Equal(NetResult.Success, await stream.Send(data.AsMemory(0, 10), CancellationToken));
        await WaitUntil(() => GetReceivers(server).Length == 2);

        var closed = canceled.SendTransmission.TransmissionId;
        Assert.Equal(closed, receiver.TransmissionId);
        Receive(client, server, CreateCloseFrame(closed));
        Assert.True(server.IsOpen);
        Assert.Equal(NetTransmissionMode.Disposed, receiver.Mode);
        Assert.Equal(NetTransmissionMode.Stream, GetReceivers(server).Single(x => x.TransmissionId == stream.SendTransmission.TransmissionId).Mode);

        // Nobody can end the later request with a copy of the frame.
        Receive(client, server, CreateCloseFrame(closed));
        Assert.Equal(NetResult.Success, await stream.Send(data.AsMemory(10), CancellationToken));
        var response = await stream.CompleteSendAndReceive(CancellationToken).WaitAsync(Limit, CancellationToken);
        Assert.Equal(NetResult.Success, response.Result);
        Assert.Equal(data.Sum(x => x), response.Value);
        canceled.Dispose(true);

        // The frame of a closing after the last request.
        Receive(client, server, CreateCloseFrame(client.LastRequestId));
        Assert.True(server.IsClosed);
    }

    [Fact]
    public async Task ALateCloseFrameEndsTheEarlierResponse()
    {
        using var client = await this.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(client);
        var server = this.FindServerConnection(client.ConnectionId);
        Assert.NotNull(server);

        // The server still sends the responses to these requests, which nobody acknowledges.
        Assert.Equal(2, await client.GetService<IBasicService>().IncrementInt(1).WaitAsync(Limit, CancellationToken));
        await WaitUntil(() => server.SendTransmissionsCount == 0);
        var newest = client.LastRequestId;
        Assert.Equal(newest, server.LastRequestId);
        var earlier = server.TryCreateSendTransmission(newest - TransmissionSequence.Step)!;
        var later = server.TryCreateSendTransmission(newest)!;

        Receive(client, server, CreateCloseFrame(newest - TransmissionSequence.Step));
        Assert.True(server.IsOpen);
        Assert.True(earlier.IsDisposed);
        Assert.False(later.IsDisposed);
        Assert.Equal(1, server.SendTransmissionsCount);

        Receive(client, server, CreateCloseFrame(newest));
        Assert.True(server.IsClosed);
        Assert.True(later.IsDisposed);
        Assert.Equal(0, server.SendTransmissionsCount);
    }

    [Fact]
    public async Task OnlyALaterRequestOpensAClosedConnection()
    {
        using var client = await this.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(client);
        var server = this.FindServerConnection(client.ConnectionId);
        Assert.NotNull(server);
        Assert.Equal(2, await client.GetService<IBasicService>().IncrementInt(1).WaitAsync(Limit, CancellationToken));

        var last = client.LastRequestId;
        Receive(client, server, CreateCloseFrame(last));
        Assert.True(server.IsClosed);

        // Frames that the network delivers after the close frame.
        byte[][] late =
        [
            CreateFrame(FrameType.Ack, -1, last),
            CreateFrame(FrameType.KnockResponse, last, 10),
            CreateFrame(FrameType.Knock, last),
            CreateFrame(FrameType.FollowingGene, last, 0),
            CreateFirstGene(last),
            CreateFirstGene(last - TransmissionSequence.Step),
            CreateFrame(FrameType.FollowingGene), // Without an id.
            CreateFrame(FrameType.FirstGene),
        ];
        foreach (var x in late)
        {
            Receive(client, server, x);
            Assert.True(server.IsClosed);
        }

        // The frames of the next request. The frame itself is too short to have another effect.
        Receive(client, server, CreateFirstGene(last + TransmissionSequence.Step));
        Assert.True(server.IsOpen);

        // The versions up to 0.65.0 do not name the last request. The connection is closed, and any request opens it again, but not an acknowledgement.
        Receive(client, server, CreateFrame(FrameType.Close));
        Assert.True(server.IsClosed);
        Receive(client, server, CreateFrame(FrameType.Ack, -1, last + TransmissionSequence.Step));
        Assert.True(server.IsClosed);
        Receive(client, server, CreateFrame(FrameType.Knock, last + TransmissionSequence.Step + TransmissionSequence.Step));
        Assert.True(server.IsOpen);
    }

    [Fact]
    public async Task ALateCloseFrameOfTheOppositeSideKeepsTheConnection()
    {
        using var client = await this.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(client);
        var opposite = client.PrepareBidirectionalConnection();
        opposite.GetContext().EnableNetService<IReopenTestService>();
        Assert.Equal(2, await client.GetService<IReopenTestService>().IncrementAtTheClient(1).WaitAsync(Limit, CancellationToken));
        var server = this.FindServerConnection(client.ConnectionId);
        Assert.NotNull(server);
        var serverOpposite = server.BidirectionalConnection;
        Assert.NotNull(serverOpposite);

        // The client had closed both sides, and has sent a request since then.
        Receive(opposite, serverOpposite, CreateCloseFrame(client.LastRequestId - TransmissionSequence.Step, opposite.LastRequestId));
        Assert.True(serverOpposite.IsOpen);
        Assert.True(server.IsOpen);
        Assert.Same(serverOpposite, server.BidirectionalConnection);
        Assert.Equal(3, await client.GetService<IReopenTestService>().IncrementAtTheClient(2).WaitAsync(Limit, CancellationToken));

        // Both sides are closed together.
        Receive(opposite, serverOpposite, CreateCloseFrame(client.LastRequestId, opposite.LastRequestId));
        Assert.True(serverOpposite.IsClosed);
        Assert.True(server.IsClosed);
        Assert.Same(serverOpposite, server.BidirectionalConnection);
        Assert.Same(server, serverOpposite.BidirectionalConnection);
    }

    [Fact]
    public async Task ACloseFrameDoesNotEndTheFirstCallOfTheServer()
    {// The server had closed the connection before it called the client for the first time. A request has opened the connection again, and the call for this request overtakes the close frame.
        using var client = await this.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(client);
        var opposite = client.PrepareBidirectionalConnection();
        opposite.GetContext().EnableNetService<IReopenTestService>();
        var service = client.GetService<IReopenTestService>();
        Assert.Equal(2, await service.Increment(1).WaitAsync(Limit, CancellationToken));
        var frame = CreateCloseFrame(0, client.LastRequestId);
        Assert.Equal(3, await service.IncrementAtTheClient(2).WaitAsync(Limit, CancellationToken));
        var server = this.FindServerConnection(client.ConnectionId);
        Assert.NotNull(server);

        // The client still answers the call. If the response ended with the closing, the server would wait for it until the timeout.
        var response = opposite.TryCreateSendTransmission(opposite.LastRequestId)!;
        Receive(server, client, frame);
        Assert.True(client.IsOpen);
        Assert.True(opposite.IsOpen);
        Assert.False(response.IsDisposed);
        response.Dispose();
        Assert.Equal(4, await service.IncrementAtTheClient(3).WaitAsync(Limit, CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALateCloseFrameEndsTheEarlierRequestsOfTheServer(bool fromTheOppositeSide)
    {// The client had received them, and nobody answers them anymore.
        using var client = await this.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(client);
        var opposite = client.PrepareBidirectionalConnection();
        opposite.GetContext().EnableNetService<IReopenTestService>();
        Assert.Equal(2, await client.GetService<IReopenTestService>().IncrementAtTheClient(1).WaitAsync(Limit, CancellationToken));
        var server = this.FindServerConnection(client.ConnectionId);
        Assert.NotNull(server);
        var serverOpposite = server.BidirectionalConnection;
        Assert.NotNull(serverOpposite);

        var earlier = serverOpposite.TryCreateSendTransmission()!;
        var later = serverOpposite.TryCreateSendTransmission()!;
        Receive(
            fromTheOppositeSide ? opposite : client,
            fromTheOppositeSide ? serverOpposite : server,
            CreateCloseFrame(client.LastRequestId - TransmissionSequence.Step, earlier.TransmissionId));
        Assert.True(server.IsOpen);
        Assert.True(serverOpposite.IsOpen);
        Assert.True(earlier.IsDisposed);
        Assert.False(later.IsDisposed); // It opens the side of the client again.
        later.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheRequestsOfBothNodesOpenAClosedConnectionAgain(bool closedByTheServer)
    {// Both sides stay together after a closing, so the client does not have to prepare the opposite side again.
        using var link = new NetworkLink(new IPEndPoint(IPAddress.Loopback, Alternative.Port)); // The endpoint belongs to this connection only.
        var node = link.GetNode(Alternative.NetNode.PublicKey);
        var client = await this.NetTerminal.Connect(node);
        Assert.NotNull(client);
        var opposite = client.PrepareBidirectionalConnection();
        opposite.GetContext().EnableNetService<IReopenTestService>();
        Assert.Equal(2, await client.GetService<IReopenTestService>().IncrementAtTheClient(1).WaitAsync(Limit, CancellationToken));
        var server = this.FindServerConnection(client.ConnectionId);
        Assert.NotNull(server);
        var serverOpposite = server.BidirectionalConnection;
        Assert.NotNull(serverOpposite);
        Connection[] sides = [client, opposite, server, serverOpposite];

        if (closedByTheServer)
        {
            server.Close();
            await WaitUntil(() => sides.All(x => x.IsClosed));
            client.Dispose();
        }
        else
        {
            client.Dispose();
            await WaitUntil(() => sides.All(x => x.IsClosed));
        }

        Assert.Same(client, await this.NetTerminal.Connect(node));
        Assert.True(client.IsOpen);
        Assert.Same(opposite, client.BidirectionalConnection);
        Assert.Equal(3, await client.GetService<IReopenTestService>().IncrementAtTheClient(2).WaitAsync(Limit, CancellationToken));
        Assert.All(sides, x => Assert.True(x.IsOpen));
        Assert.Same(client, opposite.BidirectionalConnection);
        Assert.Same(serverOpposite, server.BidirectionalConnection);
        Assert.Same(server, serverOpposite.BidirectionalConnection);
        client.Dispose();
    }

    [Theory]
    [InlineData(0u, 0u)]
    [InlineData(100u, 0u)] // The server has closed the connection before it has received a request.
    [InlineData(0u, 100u)] // The server has not sent any request.
    public async Task ACloseFrameOfOneSideClosesBothSides(uint created, uint received)
    {
        foreach (var fromTheOppositeSide in new[] { false, true, })
        {
            using var client = await this.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
            Assert.NotNull(client);
            var opposite = client.PrepareBidirectionalConnection();
            var server = this.FindServerConnection(client.ConnectionId);
            Assert.NotNull(server);
            var serverOpposite = server.PrepareBidirectionalConnection();

            // The client is told by one of the two frames, and the other one was lost.
            Receive(fromTheOppositeSide ? serverOpposite : server, fromTheOppositeSide ? opposite : client, CreateCloseFrame(created, received));
            Assert.True(client.IsClosed);
            Assert.True(opposite.IsClosed);

            // The same for the server.
            Receive(fromTheOppositeSide ? opposite : client, fromTheOppositeSide ? serverOpposite : server, CreateCloseFrame(created, received));
            Assert.True(server.IsClosed);
            Assert.True(serverOpposite.IsClosed);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALateCloseFrameOfTheServerKeepsAReopenedConnection(bool oppositeSideFirst)
    {// The server sends a frame for each side. The application connects again after the first one.
        using var link = new NetworkLink(new IPEndPoint(IPAddress.Loopback, Alternative.Port)); // The endpoint belongs to this connection only.
        var node = link.GetNode(Alternative.NetNode.PublicKey);
        using var client = await this.NetTerminal.Connect(node);
        Assert.NotNull(client);
        var opposite = client.PrepareBidirectionalConnection();
        opposite.GetContext().EnableNetService<IReopenTestService>();
        var service = client.GetService<IReopenTestService>();
        Assert.Equal(2, await service.IncrementAtTheClient(1).WaitAsync(Limit, CancellationToken));
        var server = this.FindServerConnection(client.ConnectionId);
        Assert.NotNull(server);
        var serverOpposite = server.BidirectionalConnection;
        Assert.NotNull(serverOpposite);

        var frame = CreateCloseFrame(serverOpposite.LastRequestId, server.LastRequestId);
        ReceiveFromServer(oppositeSideFirst);
        Assert.True(client.IsClosed);
        Assert.True(opposite.IsClosed);

        // The application connects again, and the other frame and copies of both arrive.
        Assert.Same(client, await this.NetTerminal.Connect(node));
        Assert.Same(opposite, client.PrepareBidirectionalConnection());
        ReceiveFromServer(!oppositeSideFirst);
        ReceiveFromServer(false);
        ReceiveFromServer(true);
        Assert.True(client.IsOpen);
        Assert.True(opposite.IsOpen);
        Assert.Equal(3, await service.IncrementAtTheClient(2).WaitAsync(Limit, CancellationToken));

        // The next closing. The server has received the last request.
        frame = CreateCloseFrame(serverOpposite.LastRequestId, server.LastRequestId);
        ReceiveFromServer(oppositeSideFirst);
        Assert.True(client.IsClosed);
        Assert.True(opposite.IsClosed);

        // Much later, a frame is not a late one. The server has closed the connection again, and no request had arrived there.
        Assert.Same(client, await this.NetTerminal.Connect(node));
        client.PrepareBidirectionalConnection();
        ReceiveFromServer(!oppositeSideFirst);
        Assert.True(client.IsOpen);
        SetField(client, "openedAgainMics", GetField<long>(client, "openedAgainMics") - NetConstants.ConnectionClosedToDisposalMics);
        ReceiveFromServer(!oppositeSideFirst);
        Assert.True(client.IsClosed);
        Assert.True(opposite.IsClosed);

        void ReceiveFromServer(bool toTheOppositeSide)
            => Receive(toTheOppositeSide ? serverOpposite : server, toTheOppositeSide ? opposite : client, frame);
    }

    [Fact]
    public async Task ACloseFrameThatCrossesTheClosingOfThisNodeKeepsAReopenedConnection()
    {// Both nodes close the connection at the same time.
        using var link = new NetworkLink(new IPEndPoint(IPAddress.Loopback, Alternative.Port));
        var node = link.GetNode(Alternative.NetNode.PublicKey);
        using var client = await this.NetTerminal.Connect(node);
        Assert.NotNull(client);
        Assert.Equal(2, await client.GetService<IReopenTestService>().Increment(1).WaitAsync(Limit, CancellationToken));
        var server = this.FindServerConnection(client.ConnectionId);
        Assert.NotNull(server);
        var frame = CreateCloseFrame(0, server.LastRequestId);

        client.Dispose();
        Assert.True(client.IsClosed);
        Assert.Same(client, await this.NetTerminal.Connect(node));
        Receive(server, client, frame);
        Assert.True(client.IsOpen);
        Assert.Equal(3, await client.GetService<IReopenTestService>().Increment(2).WaitAsync(Limit, CancellationToken));

        // The versions up to 0.65.0 do not name the requests.
        Receive(server, client, CreateFrame(FrameType.Close));
        Assert.True(client.IsClosed);
    }

    [Fact]
    public async Task TheCloseFramesNameTheEndedRequests()
    {
        var packets = this.CreatePacketTerminal();
        var terminal = this.CreateConnectionTerminal();
        try
        {
            // The client side alone.
            var client = this.CreateConnection(terminal, packets);
            Register(terminal, client);
            client.TryCreateSendTransmission();
            client.Dispose();
            Assert.Equal([CreateCloseFrame(client.LastRequestId, 0)], TakeCloseFrames(packets, client));

            // Both sides of a connection. Each of them sends a frame, which names the requests of both.
            client.OpenAgain();
            client.TryCreateSendTransmission();
            var opposite = client.PrepareBidirectionalConnection();
            SetField(opposite, "newestRequestId", 100u);
            client.Dispose();
            Assert.True(opposite.IsClosed);
            var both = CreateCloseFrame(client.LastRequestId, 100);
            Assert.Equal([both, both], TakeCloseFrames(packets, client));

            client.OpenAgain();
            client.PrepareBidirectionalConnection();
            opposite.Close();
            Assert.True(client.IsClosed);
            Assert.Equal([both, both], TakeCloseFrames(packets, client));

            // An unused connection.
            client.OpenAgain();
            client.PrepareBidirectionalConnection();
            client.LastEventMics = 0;
            terminal.Clean();
            Assert.True(client.IsClosed);
            Assert.True(opposite.IsClosed);
            Assert.Equal([both, both], TakeCloseFrames(packets, client));

            // A side that was opened again alone, because the other node has sent a request.
            terminal.ReopenServerConnection(opposite);
            Assert.True(opposite.IsOpen);
            opposite.LastEventMics = 0;
            terminal.Clean();
            Assert.True(client.IsClosed);
            Assert.True(opposite.IsClosed);
            Assert.Equal([both], TakeCloseFrames(packets, client));

            // A server that has not received any request.
            using var server = new ServerConnection(packets, terminal, 42, client.DestinationNode, client.DestinationEndpoint);
            server.Initialize(new ConnectionAgreement(), new byte[Connection.EmbryoSize]);
            Register(terminal, server);
            server.Close();
            Assert.Equal([CreateCloseFrame(0, 0)], TakeCloseFrames(packets, server));
        }
        finally
        {
            await terminal.Terminate(CancellationToken);
            packets.Stop();
        }
    }

    [Fact]
    public async Task ACloseFrameNamesARequestThatArrivesAtTheSameTime()
    {// The closing ends the request without a response. If the frame did not name it, the client would wait for the response until the timeout.
        var packets = this.CreatePacketTerminal();
        var terminal = this.CreateConnectionTerminal();
        try
        {
            using var client = this.CreateConnection(terminal, packets);
            using var server = new ServerConnection(packets, terminal, 42, client.DestinationNode, client.DestinationEndpoint);
            server.Initialize(new ConnectionAgreement(), new byte[Connection.EmbryoSize]);
            Register(terminal, server);

            Task closing;
            using (GetField<ReceiveTransmission.GoshujinClass>(server, "receiveTransmissions").LockObject.EnterScope())
            {// The thread that receives the request holds the lock, and it has already seen that the connection is open.
                closing = Task.Run(server.Close, CancellationToken);
                Assert.True(SpinWait.SpinUntil(() => server.IsClosed, Limit));
                Thread.Sleep(50); // The closing goes on as far as it can.
                SetField(server, "newestRequestId", 100u);
            }

            await closing.WaitAsync(Limit, CancellationToken);
            Assert.Equal([CreateCloseFrame(0, 100)], TakeCloseFrames(packets, server));
        }
        finally
        {
            await terminal.Terminate(CancellationToken);
            packets.Stop();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheNodeThatHasAcceptedAnIdleConnectionClosesItLater(bool bidirectional)
    {// Both nodes close an idle connection. The close frame of the server could cross a request, which was executed, although the caller got Closed.
        var packets = this.CreatePacketTerminal();
        var terminal = this.CreateConnectionTerminal();
        try
        {
            var client = this.CreateConnection(terminal, packets);
            Register(terminal, client);
            using var server = new ServerConnection(packets, terminal, client.ConnectionId + 1, client.DestinationNode, client.DestinationEndpoint);
            server.Initialize(client.Agreement, new byte[Connection.EmbryoSize]);
            Register(terminal, server);
            Connection[] connected = bidirectional ? [client, client.PrepareBidirectionalConnection()] : [client];
            Connection[] accepted = bidirectional ? [server, server.PrepareBidirectionalConnection()] : [server];
            Assert.Equal(client.Agreement.MinimumConnectionRetentionMics, client.MaxIdleTransmissionMics); // Both nodes have the same limit.

            Clean(client.MaxIdleTransmissionMics - Mics.FromSeconds(1));
            Assert.All(connected, x => Assert.True(x.IsOpen));
            Assert.All(accepted, x => Assert.True(x.IsOpen));

            Clean(client.MaxIdleTransmissionMics + Mics.FromSeconds(1)); // Clean() is called every second.
            Assert.All(connected, x => Assert.True(x.IsClosed));
            Assert.All(accepted, x => Assert.True(x.IsOpen));

            Clean(client.MaxIdleTransmissionMics + NetConstants.AcceptedConnectionMarginMics + Mics.FromSeconds(1)); // The frame of the other node was lost.
            Assert.All(accepted, x => Assert.True(x.IsClosed));

            void Clean(long idleMics)
            {// Both sides of a node are closed together.
                foreach (var x in connected.Concat(accepted))
                {
                    x.LastEventMics = Mics.GetSystem() - idleMics;
                }

                terminal.Clean();
            }
        }
        finally
        {
            await terminal.Terminate(CancellationToken);
            packets.Stop();
        }
    }

    [Fact]
    public async Task BothSidesAreKeptAndReleasedTogether()
    {// Every packet keeps both sides open, and the peer can use a direction as long as the other one is open. A side that was released alone would not answer anymore.
        var packets = this.CreatePacketTerminal();
        var terminal = this.CreateConnectionTerminal();
        try
        {
            var client = this.CreateConnection(terminal, packets);
            Register(terminal, client);
            var opposite = client.PrepareBidirectionalConnection();

            // The side of the server does not decide alone.
            opposite.LastEventMics = 1;
            terminal.Clean();
            Assert.True(client.IsOpen);
            Assert.True(opposite.IsOpen);

            // One side is open, because a request has opened it again.
            client.Dispose();
            terminal.ReopenServerConnection(opposite);
            Clean();
            Assert.True(client.IsClosed);
            Assert.True(opposite.IsClosed); // It was not used anymore.
            terminal.ReopenServerConnection(opposite);
            client.LastEventMics = 1;
            terminal.Clean();
            Assert.True(client.IsClosed);
            Assert.True(opposite.IsOpen);

            client.OpenAgain();
            client.ChangeStateInternal(Connection.State.Closed);
            opposite.Close();
            client.OpenAgain();
            opposite.LastEventMics = 1;
            terminal.Clean();
            Assert.True(client.IsOpen);
            Assert.True(opposite.IsClosed);

            // The request of the server is answered on the same side as before.
            Receive(client, opposite, CreateFirstGene(1));
            Assert.True(opposite.IsOpen);
            Assert.Same(opposite, client.BidirectionalConnection);

            // Both are closed.
            client.Dispose();
            Assert.True(opposite.IsClosed);
            Clean();
            Assert.True(client.IsDisposed);
            Assert.True(opposite.IsDisposed);

            void Clean()
            {
                client.LastEventMics = 1;
                opposite.LastEventMics = 1;
                terminal.Clean();
            }
        }
        finally
        {
            await terminal.Terminate(CancellationToken);
            packets.Stop();
        }
    }

    [Fact]
    public async Task ASideOfAConnectionThatWasOpenedAgainIsNotClosed()
    {// The two sides are closed one after the other. In between, another thread can open the connection again.
        var packets = this.CreatePacketTerminal();
        var terminal = this.CreateConnectionTerminal();
        try
        {
            var client = this.CreateConnection(terminal, packets);
            using var server = new ServerConnection(packets, terminal, client.ConnectionId, client.DestinationNode, client.DestinationEndpoint);
            server.Initialize(client.Agreement, new byte[Connection.EmbryoSize]);
            Register(terminal, server);
            var opposite = server.PrepareBidirectionalConnection();
            var earlier = opposite.TryCreateSendTransmission()!;
            var closed = default(ClosedRequests).Add(opposite);
            var later = opposite.TryCreateSendTransmission()!;

            terminal.CloseOppositeSide(opposite, true, closed);
            Assert.True(opposite.IsOpen);
            Assert.True(earlier.IsDisposed);
            Assert.False(later.IsDisposed);
            Assert.Empty(PacketTerminalAccess.GetPackets(packets));

            // Nobody has opened it.
            server.ChangeStateInternal(Connection.State.Closed);
            terminal.CloseOppositeSide(opposite, true, closed);
            Assert.True(opposite.IsClosed);
            Assert.True(later.IsDisposed);
            Assert.Equal(CreateCloseFrame(opposite.LastRequestId, 0), Decrypt(client, Assert.Single(PacketTerminalAccess.GetPackets(packets)).MemoryOwner));

            // It was released in the meantime.
            opposite.Goshujin = null;
            terminal.CloseOppositeSide(opposite, true, closed);
            Assert.Single(PacketTerminalAccess.GetPackets(packets));
        }
        finally
        {
            await terminal.Terminate(CancellationToken);
            packets.Stop();
        }
    }

    #endregion

    #region Knock

    [Fact]
    public async Task ThePeerIsToldThatTheConnectionWasOpenedAgain()
    {// The peer keeps its closed side for a while only. A request that comes later would not be answered.
        var packets = this.CreatePacketTerminal();
        var terminal = this.CreateConnectionTerminal();
        try
        {
            var client = this.CreateConnection(terminal, packets);
            client.Agreement.MinimumConnectionRetentionMics = Mics.FromMinutes(1);
            Register(terminal, client);
            terminal.Clean();
            Assert.Equal(0, TakeKnocks());

            // As long as the application does not send a request, but not forever.
            client.Dispose();
            client.OpenAgain();
            Assert.Equal(0, TakeKnocks()); // The first request usually follows at once.
            var seconds = (int)(NetConstants.ConnectionClosedToDisposalMics / Mics.FromSeconds(1));
            for (var i = 0; i < seconds + 2; i++)
            {
                terminal.Clean();
                Assert.Equal(i < seconds ? 1 : 0, TakeKnocks());
            }

            // A request opens the side of the peer when it is sent, but not when it is only created, for example a stream without data.
            client.IncrementSendCount(); // An earlier request
            client.Dispose();
            client.OpenAgain();
            terminal.Clean();
            Assert.Equal(1, TakeKnocks());
            client.TryCreateSendTransmission();
            terminal.Clean();
            Assert.Equal(1, TakeKnocks());
            client.IncrementSendCount();
            terminal.Clean();
            terminal.Clean();
            Assert.Equal(0, TakeKnocks());

            // The connection was closed again.
            client.OpenAgain();
            client.Dispose();
            terminal.Clean();
            Assert.Equal(0, TakeKnocks());

            // The peer releases its side soon.
            client.ClosedMics -= (NetConstants.ConnectionClosedToDisposalMics / 2) + 1;
            client.OpenAgain();
            Assert.True(client.IsOpen);
            Assert.Equal(1, TakeKnocks());

            // The connection is open, and is returned to another caller. The peer would close it earlier than this node.
            client.TryCreateSendTransmission();
            client.IncrementSendCount();
            terminal.Clean();
            Assert.Equal(0, TakeKnocks());
            client.LastEventMics = 1;
            Assert.Same(client, await terminal.Connect(new(new NetAddress(IPAddress.Loopback, 12345), Alternative.NetNode.PublicKey), Connection.ConnectMode.ReuseOnly));
            Assert.InRange(Mics.FastSystem - client.LastEventMics, 0, Mics.FromSeconds(10));
            Assert.Equal(0, TakeKnocks());
            for (var i = 0; i < seconds + 2; i++)
            {
                terminal.Clean();
                Assert.Equal(i < seconds ? 1 : 0, TakeKnocks());
            }

            int TakeKnocks()
            {
                var frames = PacketTerminalAccess.GetPackets(packets).Select(x => Decrypt(client, x.MemoryOwner)).Where(x => BitConverter.ToUInt16(x) == (ushort)FrameType.Knock).ToArray();
                Assert.All(frames, x => Assert.Equal(CreateFrame(FrameType.Knock, client.LastRequestId + TransmissionSequence.Step), x));
                GetField<Queue<NetSender.Item>>(packets, "frames").Clear();
                return frames.Length;
            }
        }
        finally
        {
            await terminal.Terminate(CancellationToken);
            packets.Stop();
        }
    }

    [Fact]
    public async Task AServerConnectionIsKeptForAReopenedConnection()
    {
        using var link = new NetworkLink(new IPEndPoint(IPAddress.Loopback, Alternative.Port)); // The endpoint belongs to this connection only.
        var node = link.GetNode(Alternative.NetNode.PublicKey);
        var client = await this.NetTerminal.Connect(node);
        Assert.NotNull(client);
        Assert.Equal(2, await client.GetService<IReopenTestService>().Increment(1).WaitAsync(Limit, CancellationToken));
        var server = this.FindServerConnection(client.ConnectionId);
        Assert.NotNull(server);
        client.Dispose();
        await WaitUntil(() => server.IsClosed);

        // The application connects again just before the server releases its side, and closes the connection without a request.
        server.LastEventMics -= NetConstants.ConnectionClosedToDisposalMics - Mics.FromSeconds(1);
        Receive(client, server, CreateCloseFrame(client.LastRequestId));
        Assert.True(server.IsClosed);
        Assert.InRange(Mics.FastSystem - server.LastEventMics, 0, NetConstants.ConnectionClosedToDisposalMics / 2);

        // The application connects again, and sends its first request later.
        client.ClosedMics -= NetConstants.ConnectionClosedToDisposalMics / 2;
        server.LastEventMics -= NetConstants.ConnectionClosedToDisposalMics / 2;
        Assert.Same(client, await this.NetTerminal.Connect(node));
        await WaitUntil(() => server.IsOpen);
        Assert.InRange(Mics.FastSystem - server.LastEventMics, 0, NetConstants.ConnectionClosedToDisposalMics / 2);
        Assert.Equal(3, await client.GetService<IReopenTestService>().Increment(2).WaitAsync(Limit, CancellationToken));
        client.Dispose();
    }

    [Fact]
    public async Task AClosingWithoutContactDoesNotExtendTheReuse()
    {// The peer releases its side a while after the closing that it knows. An application that only connects and disconnects would keep the side of the client.
        var packets = this.CreatePacketTerminal();
        var terminal = this.CreateConnectionTerminal();
        try
        {
            var client = this.CreateConnection(terminal, packets);
            Register(terminal, client);
            using var server = new ServerConnection(packets, terminal, client.ConnectionId, client.DestinationNode, client.DestinationEndpoint);
            server.Initialize(client.Agreement, new byte[Connection.EmbryoSize]);

            // The handshake has shown that the peer is there.
            client.Dispose();
            Assert.InRange(Mics.FastSystem - client.ClosedMics, 0, NetConstants.ConnectionClosedToDisposalMics / 2);

            var closed = client.ClosedMics - Mics.FromSeconds(1);
            client.ClosedMics = closed;
            for (var i = 0; i < 2; i++)
            {
                Assert.Same(client, await Connect());
                client.Dispose();
                Assert.Equal(closed, client.ClosedMics);
            }

            client.ClosedMics = Mics.FastSystem - NetConstants.ConnectionClosedToDisposalMics - Mics.FromSeconds(1);
            Assert.InRange(Mics.FastSystem - client.LastEventMics, 0, NetConstants.ConnectionClosedToDisposalMics / 2);
            Assert.Null(await Connect());

            // A packet of the peer.
            client.ClosedMics = closed;
            Assert.Same(client, await Connect());
            Receive(server, client, CreateFrame(FrameType.KnockResponse, 1, 1));
            client.Dispose();
            Assert.True(client.ClosedMics > closed);

            // It counts for the open connection only.
            client.ClosedMics = closed;
            Assert.Same(client, await Connect());
            client.Dispose();
            Assert.Equal(closed, client.ClosedMics);
        }
        finally
        {
            await terminal.Terminate(CancellationToken);
            packets.Stop();
        }

        Task<ClientConnection?> Connect()
            => terminal.Connect(new(new NetAddress(IPAddress.Loopback, 12345), Alternative.NetNode.PublicKey), Connection.ConnectMode.ReuseOnly);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACloseFrameKeepsBothSidesOfTheAcceptingNode(bool fromTheOppositeSide)
    {// The other node can open the connection again for a while after each closing. One of its two frames is enough.
        var packets = this.CreatePacketTerminal();
        var terminal = this.CreateConnectionTerminal();
        try
        {
            var client = this.CreateConnection(terminal, packets);
            var opposite = new ServerConnection(client);
            using var server = new ServerConnection(packets, terminal, client.ConnectionId, client.DestinationNode, client.DestinationEndpoint);
            server.Initialize(client.Agreement, new byte[Connection.EmbryoSize]);
            Register(terminal, server);
            var serverOpposite = server.PrepareBidirectionalConnection();
            server.Close();
            server.LastEventMics = 1;
            serverOpposite.LastEventMics = 1;
            Receive(fromTheOppositeSide ? opposite : client, fromTheOppositeSide ? serverOpposite : server, CreateCloseFrame(0));
            Assert.NotEqual(1, server.LastEventMics);
            Assert.NotEqual(1, serverOpposite.LastEventMics);

            // The node that has connected decides by itself.
            client.ChangeStateInternal(Connection.State.Closed);
            client.LastEventMics = 1;
            opposite.LastEventMics = 1;
            Receive(fromTheOppositeSide ? serverOpposite : server, fromTheOppositeSide ? opposite : client, CreateCloseFrame(0));
            Assert.Equal(1, client.LastEventMics);
        }
        finally
        {
            await terminal.Terminate(CancellationToken);
            packets.Stop();
        }
    }

    [Fact]
    public async Task EveryKnockForTheNextRequestKeepsTheConnection()
    {
        var packets = this.CreatePacketTerminal();
        var terminal = this.CreateConnectionTerminal();
        try
        {
            var client = this.CreateConnection(terminal, packets);
            using var server = new ServerConnection(packets, terminal, client.ConnectionId, client.DestinationNode, client.DestinationEndpoint);
            server.Initialize(client.Agreement, new byte[Connection.EmbryoSize]);
            Register(terminal, server);

            // No request has arrived yet, or it has ended.
            foreach (var newest in new uint[] { 0, 100, })
            {
                SetField(server, "newestRequestId", newest);
                server.LastEventMics = 1;
                Receive(client, server, CreateFrame(FrameType.Knock, newest + TransmissionSequence.Step));
                Assert.NotEqual(1, server.LastEventMics);
            }

            // A knock that was sent before the last request.
            server.LastEventMics = 1;
            Receive(client, server, CreateFrame(FrameType.Knock, 100));
            Assert.Equal(1, server.LastEventMics);
        }
        finally
        {
            await terminal.Terminate(CancellationToken);
            packets.Stop();
        }
    }

    #endregion

    #region Order

    [Fact]
    public void NoGeneOvertakesTheCloseFrame()
    {// A round sends a part of the waiting frames only, and the genes follow in the same round.
        var packets = this.CreatePacketTerminal();
        var connections = this.CreateConnectionTerminal();
        var sender = this.CreateSender();
        using var connection = this.CreateConnection(connections, packets);
        using var other = this.CreateConnection(connections, packets, 12346);
        try
        {
            for (var i = 0; i < (2 * PacketTerminal.FrameCapacityPerRound) + 5; i++)
            {
                connection.SendReceivePosition(1, i);
            }

            // Closed and opened again.
            connection.SendCloseFrame(default);
            SendBlock(connection);
            SendBlock(other);
            SendRound();
            Assert.Equal(0, connection.SendCount);
            Assert.Equal(1, other.SendCount); // The other connections do not wait.
            SendRound();
            Assert.Equal(0, connection.SendCount);
            SendRound(); // Sends the close frame.
            Assert.Equal(1, connection.SendCount);

            // Later frames do not delay the connection.
            for (var i = 0; i < 2 * PacketTerminal.FrameCapacityPerRound; i++)
            {
                connection.SendReceivePosition(1, i);
            }

            SendBlock(connection);
            SendRound();
            Assert.Equal(2, connection.SendCount);
        }
        finally
        {
            sender.Stop();
            packets.Stop();
        }

        void SendRound()
        {
            typeof(NetSender).GetMethod("Prepare", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sender, null);
            packets.ProcessSend(sender);
            connections.ProcessSend(sender);
        }

        static void SendBlock(ClientConnection connection)
        {
            var memory = BytePool.Default.Rent(100).AsMemory(0, 100);
            Assert.Equal(NetResult.Success, connection.TryCreateSendTransmission()!.SendBlock(0, 1, memory, default));
            memory.Return();
        }
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(uint.MaxValue - 5)]
    [InlineData(0x1234_5678u)]
    public void TheIdsTellTheOrderOfTheTransmissions(uint start)
    {
        const uint Limit = 1 << 16;

        Assert.True(TransmissionSequence.IsUpTo(start, start));
        Assert.False(TransmissionSequence.IsAfter(start, start));
        foreach (var count in new uint[] { 1, 2, 100, Limit - 1, Limit, Limit + 1, 1u << 31, })
        {// count: the number of transmissions from one to the other.
            var later = start + (count * TransmissionSequence.Step);
            Assert.Equal(count <= Limit, TransmissionSequence.IsAfter(later, start));
            Assert.False(TransmissionSequence.IsAfter(start, later));
            Assert.Equal(count < Limit, TransmissionSequence.IsUpTo(start, later));
            Assert.False(TransmissionSequence.IsUpTo(later, start));
        }
    }

    [Fact]
    public void NoTransmissionIsBeforeOrAfterTheMissingOne()
    {// 0: no request has arrived, or the connection was not closed. The ids of a sequence can be on both sides of it.
        const uint After = TransmissionSequence.Step;
        const uint Before = unchecked(0 - TransmissionSequence.Step);

        Assert.False(TransmissionSequence.IsUpTo(0, 0));
        Assert.False(TransmissionSequence.IsAfter(0, 0));
        foreach (var x in new uint[] { After, Before, })
        {
            Assert.False(TransmissionSequence.IsUpTo(x, 0));
            Assert.False(TransmissionSequence.IsUpTo(0, x));
            Assert.False(TransmissionSequence.IsAfter(x, 0));
            Assert.False(TransmissionSequence.IsAfter(0, x));
        }

        Assert.True(TransmissionSequence.IsAfter(After, Before));
        Assert.True(TransmissionSequence.IsUpTo(Before, After));
    }

    #endregion

    private static byte[] CreateCloseFrame(uint created, uint received = 0)
        => CreateFrame(FrameType.Close, created, received);

    private static byte[] CreateFirstGene(uint transmissionId)
        => [.. CreateFrame(FrameType.FirstGene), .. BitConverter.GetBytes((ushort)0), .. BitConverter.GetBytes(transmissionId)];

    private static byte[] CreateFrame(FrameType frameType, params long[] values)
        => [.. BitConverter.GetBytes((ushort)frameType), .. values.SelectMany(x => BitConverter.GetBytes((uint)x))];

    private static void Receive(Connection source, Connection destination, byte[] frame)
    {// The destination receives the frame like one from the network.
        Assert.True(source.CreatePacket(frame, out var packet));
        try
        {
            destination.ProcessReceive(packet);
        }
        finally
        {
            packet.Return();
        }
    }

    private static byte[] Decrypt(Connection connection, BytePool.RentedMemory packet)
    {
        var span = packet.Span.ToArray().AsSpan();
        var salt = BitConverter.ToUInt32(span.Slice(RelayHeader.RelayIdLength));
        var nonce = BitConverter.ToUInt64(span.Slice(PacketHeader.Length));
        span = span.Slice(PacketHeader.Length + ProtectedPacket.Length);
        Assert.True(connection.TryDecrypt(salt, nonce, span, span.Length, out var written));
        return span.Slice(0, written).ToArray();
    }

    private static byte[][] TakeCloseFrames(PacketTerminal packets, Connection connection)
    {
        var frames = PacketTerminalAccess.GetPackets(packets).Select(x => Decrypt(connection, x.MemoryOwner)).Where(x => BitConverter.ToUInt16(x) == (ushort)FrameType.Close).ToArray();
        GetField<Queue<NetSender.Item>>(packets, "frames").Clear();
        return frames;
    }

    private static void Register(ConnectionTerminal terminal, ClientConnection connection)
    {
        var connections = GetField<ClientConnection.GoshujinClass>(terminal, "clientConnections");
        using (connections.LockObject.EnterScope())
        {
            connection.Goshujin = connections;
        }
    }

    private static void Register(ConnectionTerminal terminal, ServerConnection connection)
    {
        var connections = GetField<ServerConnection.GoshujinClass>(terminal, "serverConnections");
        using (connections.LockObject.EnterScope())
        {
            connection.Goshujin = connections;
        }
    }

    private static ReceiveTransmission[] GetReceivers(Connection connection)
    {
        var receivers = GetField<ReceiveTransmission.GoshujinClass>(connection, "receiveTransmissions");
        using (receivers.LockObject.EnterScope())
        {
            return receivers.Where(x => x.Mode != NetTransmissionMode.Disposed).ToArray();
        }
    }

    private static T GetField<T>(object instance, string name)
        => (T)FindField(instance, name).GetValue(instance)!;

    private static void SetField(object instance, string name, object value)
        => FindField(instance, name).SetValue(instance, value);

    private static FieldInfo FindField(object instance, string name)
    {
        for (var type = instance.GetType(); type is not null; type = type.BaseType)
        {// A private field belongs to the class that declares it.
            if (type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly) is { } field)
            {
                return field;
            }
        }

        throw new MissingFieldException(name);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var limit = Environment.TickCount64 + (long)Limit.TotalMilliseconds;
        while (!condition())
        {
            Assert.True(Environment.TickCount64 < limit, "The state was not reached.");
            await Task.Delay(1, CancellationToken);
        }
    }

    private ServerConnection? FindServerConnection(ulong connectionId)
    {
        var connections = GetField<ServerConnection.GoshujinClass>(this.fixture.NetUnit.Alternative!.ConnectionTerminal, "serverConnections");
        using (connections.LockObject.EnterScope())
        {
            return connections.ConnectionIdChain.TryGetValue(connectionId, out var connection) ? connection : null;
        }
    }

    private ClientConnection CreateConnection(ConnectionTerminal connections, PacketTerminal packets, ushort port = 12345)
    {// The connection is not registered, and nothing answers at its endpoint.
        var connection = new ClientConnection(packets, connections, port, Alternative.NetNode, new(0, new IPEndPoint(IPAddress.Loopback, port)));
        connection.Initialize(new ConnectionAgreement { MaxStreamLength = 1_000, }, new byte[Connection.EmbryoSize]);
        return connection;
    }

    private ConnectionTerminal CreateConnectionTerminal()
        => new(this.fixture.NetUnit.ServiceProvider, this.fixture.NetUnit.NetTerminal); // No thread processes it.

    private PacketTerminal CreatePacketTerminal()
        => new(this.fixture.NetUnit.NetBase, this.fixture.NetUnit.NetTerminal, this.fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>().RootLogService.GetLogger<PacketTerminal>());

    private NetSender CreateSender()
        => new(this.fixture.NetUnit.NetTerminal, this.fixture.NetUnit.NetBase, this.fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>().RootLogService.GetLogger<NetSender>());
}
