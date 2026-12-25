// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Net;
using System.Reflection;
using Arc.Collections;
using Arc.Threading;
using Arc.Unit;
using Microsoft.Extensions.DependencyInjection;
using Netsphere;
using Netsphere.Core;
using Netsphere.Crypto;
using Netsphere.Packet;
using Xunit;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// Which connections <see cref="NetTerminal.Connect"/> returns again, how a connection ends whose peer is gone, and the limits of a handshake.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class ConnectionReuseAuditTest
{
    private readonly NetFixture fixture;

    public ConnectionReuseAuditTest(NetFixture fixture) => this.fixture = fixture;

    private NetTerminal NetTerminal => this.fixture.NetUnit.NetTerminal;

    [Fact]
    public async Task AClientReconnectsAfterTheServerHasLostTheConnection()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var link = new NetworkLink(new IPEndPoint(IPAddress.Loopback, Alternative.NetNode.Address.Port)); // Its own port: only this test connects to it.
        var node = link.GetNode(Alternative.NetNode.PublicKey);
        var first = await this.NetTerminal.Connect(node);
        Assert.NotNull(first);
        Assert.Equal(2, await first.GetService<IBasicService>().IncrementInt(1));

        // The connection is used again as long as the server answers.
        var second = await this.NetTerminal.Connect(node);
        Assert.Same(first, second);
        second!.Dispose();

        // The server is restarted, for example. It ignores the packets of a connection that it does not know.
        this.ForgetServerConnection(first.ConnectionId);
        first.Agreement.TransmissionTimeout = TimeSpan.FromMilliseconds(300);
        Assert.Equal(0, await first.GetService<IBasicService>().IncrementInt(1));
        first.Dispose();

        // The application keeps trying, which used to keep the lost connection alive.
        for (var i = 0; i < 5; i++)
        {
            using var connection = await this.NetTerminal.Connect(node);
            Assert.NotNull(connection);
            if (await connection.GetService<IBasicService>().IncrementInt(1).WaitAsync(timeout.Token) == 2)
            {
                Assert.NotSame(first, connection);
                return;
            }
        }

        Assert.Fail("Every attempt used the lost connection.");
    }

    [Fact]
    public async Task OnlyAPacketOfThePeerShowsThatItIsThere()
    {
        var (terminal, connection) = this.CreateTrackedConnection("10.1.4.1");
        try
        {
            Assert.Same(connection, await Reuse());

            // Genes were sent, and nothing came back within the timeout.
            var timeoutMics = Mics.FromTimeSpan(connection.Agreement.TransmissionTimeout);
            SetSilence(connection, timeoutMics - Mics.FromSeconds(1));
            Assert.False(connection.IsUnresponsive);
            Assert.Same(connection, await Reuse());
            SetSilence(connection, timeoutMics + Mics.FromSeconds(1));
            Assert.True(connection.IsUnresponsive);
            Assert.Null(await Reuse());

            // The connection stays open, because the peer may only be unreachable.
            connection.UpdateLastEventMics();
            terminal.Clean();
            Assert.True(connection.IsOpen);

            // An authenticated packet arrives.
            using var server = new ServerConnection(connection);
            Receive(connection, server);
            Assert.False(connection.IsUnresponsive);
            Assert.Same(connection, await Reuse());
        }
        finally
        {
            await terminal.Terminate(TestContext.Current.CancellationToken);
        }

        Task<ClientConnection?> Reuse()
            => terminal.Connect(connection.DestinationNode, Connection.ConnectMode.ReuseOnly);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(60)] // The server keeps an idle connection for a minute.
    public async Task AConnectionThatThePeerHasReleasedIsClosed(int retentionSeconds)
    {
        var (terminal, connection) = this.CreateTrackedConnection("10.1.4.2");
        try
        {
            connection.Agreement.MinimumConnectionRetentionMics = Mics.FromSeconds(retentionSeconds);
            var released = Math.Max(Mics.FromSeconds(retentionSeconds), connection.MaxIdleTransmissionMics) + NetConstants.ConnectionReleaseMarginMics;
            SetSilence(connection, released - Mics.FromSeconds(1));
            connection.UpdateLastEventMics(); // The application keeps sending requests.
            terminal.Clean();
            Assert.True(connection.IsOpen);

            SetSilence(connection, released + Mics.FromSeconds(1));
            connection.UpdateLastEventMics();
            terminal.Clean();
            Assert.True(connection.IsClosed);
            Assert.Equal(NetResult.Closed, await connection.Send(1, 0, TestContext.Current.CancellationToken));
        }
        finally
        {
            await terminal.Terminate(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task AServerConnectionIsNotClosedByAnUnansweredResponse()
    {// A client that has given up does not acknowledge the response.
        var (terminal, client) = this.CreateTrackedConnection("10.1.4.3");
        try
        {
            var server = new ServerConnection(client);
            Register(terminal, server);
            SetSilence(server, Mics.FromSeconds(1_000));
            server.UpdateLastEventMics();
            terminal.Clean();
            Assert.True(server.IsOpen);
        }
        finally
        {
            await terminal.Terminate(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task AVeryLongRetentionDoesNotOverflow()
    {
        var (terminal, connection) = this.CreateTrackedConnection("10.1.4.4");
        try
        {
            connection.Agreement.MinimumConnectionRetentionMics = long.MaxValue;
            terminal.Clean();
            Assert.True(connection.IsOpen);
        }
        finally
        {
            await terminal.Terminate(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task GenesAreMarkedUntilThePeerAnswers()
    {
        var (terminal, connection) = this.CreateTrackedConnection("10.1.4.5");
        var sender = this.CreateSender();
        try
        {
            // A request that has not left yet does not count.
            var transmission = SendBlock(connection);
            Assert.Equal(0, GetSilenceStart(connection));
            PrepareSender(sender);
            terminal.ProcessSend(sender);
            Assert.Equal(1, connection.SendCount);
            var start = GetSilenceStart(connection);
            Assert.NotEqual(0, start);

            // Further genes do not move the start.
            SetSilence(connection, Mics.FromSeconds(1));
            start = GetSilenceStart(connection);
            SendBlock(connection);
            PrepareSender(sender);
            terminal.ProcessSend(sender);
            Assert.Equal(2, connection.SendCount);
            Assert.Equal(start, GetSilenceStart(connection));

            // Neither closing nor reopening the connection shows that the peer is there. Only its packet does.
            using var server = new ServerConnection(connection);
            connection.ChangeStateInternal(Connection.State.Closed);
            Assert.Equal(start, GetSilenceStart(connection));
            connection.ChangeStateInternal(Connection.State.Open);
            Assert.Equal(start, GetSilenceStart(connection));
            Receive(connection, server);
            Assert.Equal(0, GetSilenceStart(connection));
            transmission.Dispose();
        }
        finally
        {
            sender.Stop();
            await terminal.Terminate(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task AClientThatGivesUpEarlyLeavesALostConnectionToo()
    {// Each request is canceled before the timeout, and the connection is disposed and requested again. The silence adds up.
        var (terminal, connection) = this.CreateTrackedConnection("10.1.4.13");
        try
        {
            var timeoutMics = Mics.FromTimeSpan(connection.Agreement.TransmissionTimeout);
            SetSilence(connection, timeoutMics - Mics.FromSeconds(1));
            var start = GetSilenceStart(connection);
            connection.Dispose();
            Assert.True(connection.IsClosed);
            Assert.Same(connection, await terminal.Connect(connection.DestinationNode, Connection.ConnectMode.ReuseOnly));
            Assert.True(connection.IsOpen);
            Assert.Equal(start, GetSilenceStart(connection));

            connection.Dispose();
            SetSilence(connection, timeoutMics + Mics.FromSeconds(1)); // Two seconds later
            Assert.Null(await terminal.Connect(connection.DestinationNode, Connection.ConnectMode.ReuseOnly));
        }
        finally
        {
            await terminal.Terminate(TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APacketOfEitherSideKeepsABidirectionalConnection(bool accepted)
    {
        var (terminal, forward) = this.CreateTrackedConnection("10.1.4.14");
        try
        {
            // The client side is the one that has connected, or the opposite side of a connection of the peer.
            ServerConnection server;
            ClientConnection client;
            if (accepted)
            {
                server = new ServerConnection(this.NetTerminal.PacketTerminal, terminal, 42, forward.DestinationNode, forward.DestinationEndpoint);
                server.Initialize(new ConnectionAgreement(), new byte[Connection.EmbryoSize]);
                Register(terminal, server);
                client = terminal.PrepareBidirectionalConnection(server);
            }
            else
            {
                client = forward;
                server = terminal.PrepareBidirectionalConnection(forward);
            }

            // A request of the client side was abandoned long ago, and since then only the peer has sent requests.
            var released = client.MaxIdleTransmissionMics + NetConstants.ConnectionReleaseMarginMics + Mics.FromSeconds(1);
            SetSilence(client, released);
            Receive(server, client); // The peer has the same keys, so this stands for a packet of its client side.
            Assert.Equal(0, GetSilenceStart(client));
            terminal.Clean();
            Assert.True(client.IsOpen);
            Assert.True(server.IsOpen);

            // Without a packet, the pair ends.
            SetSilence(client, released);
            client.UpdateLastEventMics();
            terminal.Clean();
            Assert.True(client.IsClosed);
        }
        finally
        {
            await terminal.Terminate(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task TheReverseSideOfAConnectionIsNotReturned()
    {
        var terminal = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, this.NetTerminal);
        try
        {
            using var clientKey = new DisposableKey();
            var (address, endpoint) = this.CreateEndpoint("10.1.4.6");
            var request = new ConnectPacket(clientKey.PublicKey, this.NetTerminal.NodePublicKey.GetHashCode(), default);
            Assert.True(terminal.PrepareServerSide(endpoint, request, new ConnectPacketResponse(new ConnectionAgreement(), endpoint), 0));
            var server = Assert.Single(GetServerConnections(terminal).ToArray());
            var reverse = terminal.PrepareBidirectionalConnection(server);
            Assert.True(reverse.IsReverse);

            // Disposing the reverse side would close the connection that the peer has opened.
            var node = new NetNode(address, clientKey.PublicKey);
            Assert.Null(await terminal.Connect(node, Connection.ConnectMode.ReuseOnly));
            Assert.True(reverse.IsOpen);
            Assert.True(server.IsOpen);
            Assert.Same(reverse, terminal.PrepareBidirectionalConnection(server));

            // A connection of this node to the same endpoint is found beside it.
            var forward = this.AddConnection(terminal, node, endpoint, 1);
            Assert.False(forward.IsReverse);
            Assert.Same(forward, await terminal.Connect(node, Connection.ConnectMode.ReuseOnly));
            forward.Dispose();
            forward.Dispose();
            Assert.True(forward.IsClosed);
            Assert.True(server.IsOpen);
        }
        finally
        {
            await terminal.Terminate(TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnsuitableConnectionDoesNotHideAnother(bool suitableFirst)
    {
        var terminal = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, this.NetTerminal);
        try
        {
            var (address, endpoint) = this.CreateEndpoint("10.1.4.7");
            var node = new NetNode(address, Alternative.PublicKey);
            var suitable = suitableFirst ? this.AddConnection(terminal, node, endpoint, 1) : default;

            // A relay connection, another node at the same address, a lost connection, and a closed one.
            this.AddConnection(terminal, node, endpoint, 2).MinimumNumberOfRelays = -1;
            using var otherKey = new DisposableKey();
            this.AddConnection(terminal, new NetNode(address, otherKey.PublicKey), endpoint, 3);
            SetSilence(this.AddConnection(terminal, node, endpoint, 4), Mics.FromSeconds(1_000));
            var closed = this.AddConnection(terminal, node, endpoint, 5);
            closed.ChangeStateInternal(Connection.State.Closed);
            suitable ??= this.AddConnection(terminal, node, endpoint, 1);

            Assert.Same(suitable, await terminal.Connect(node, Connection.ConnectMode.ReuseOnly));
            Assert.True(closed.IsClosed);

            // Without an open connection, the closed one is opened again.
            SetSilence(suitable, Mics.FromSeconds(1_000));
            Assert.Same(closed, await terminal.Connect(node, Connection.ConnectMode.ReuseOnly));
            Assert.True(closed.IsOpen);
        }
        finally
        {
            await terminal.Terminate(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task ServerConnectionsWithoutAnAuthenticatedPacketAreLimited()
    {
        const int Limit = 3;
        var terminal = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, this.NetTerminal) { MaxUnauthenticatedServerConnections = Limit, };
        try
        {
            using var key = SeedKey.NewEncryption();
            var (address, endpoint) = this.CreateEndpoint("10.1.4.8");
            var node = new NetNode(address, this.NetTerminal.NodePublicKey);
            ConnectPacket request = default!;
            ConnectPacketResponse response = default!;
            for (var i = 0; i < Limit; i++)
            {
                Assert.True(Accept());
            }

            Assert.False(Accept());
            Assert.Equal(Limit, GetServerConnections(terminal).Count);
            terminal.Clean();
            Assert.False(Accept());

            // A client that has sent an authenticated packet does not count anymore.
            var last = GetServerConnections(terminal).ToArray().Single(x => IsClientOf(x));
            var client = terminal.PrepareClientSide(node, endpoint, key, this.NetTerminal.NodePublicKey, request, response)!;
            Assert.Equal(client.ConnectionId, last.ConnectionId);
            Assert.False(last.Authenticated);
            Receive(last, client);
            Assert.True(last.Authenticated);
            terminal.Clean();
            Assert.True(Accept());
            Assert.False(Accept());

            bool Accept()
            {
                var newRequest = new ConnectPacket(key.GetEncryptionPublicKey(), this.NetTerminal.NodePublicKey.GetHashCode(), default);
                var newResponse = new ConnectPacketResponse(new ConnectionAgreement(), endpoint);
                var accepted = terminal.PrepareServerSide(endpoint, newRequest, newResponse, 0);
                if (accepted)
                {
                    (request, response) = (newRequest, newResponse);
                }

                return accepted;
            }

            bool IsClientOf(ServerConnection connection)
                => terminal.PrepareClientSide(node, endpoint, key, this.NetTerminal.NodePublicKey, request, response)!.ConnectionId == connection.ConnectionId;
        }
        finally
        {
            await terminal.Terminate(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public void AnAgreementThatCannotWorkIsRejected()
    {
        ConnectionAgreement[] invalid =
        [
            new() { MaxTransmissions = 0, },
            new() { MaxBlockSize = -1, },
            new() { StreamBufferSize = -1, },
            new() { TransmissionTimeout = TimeSpan.Zero, },
            new() { TransmissionTimeout = Timeout.InfiniteTimeSpan, },
            new() { TransmissionTimeout = TimeSpan.MaxValue, },
            new() { TransmissionTimeout = ConnectionAgreement.MaxTransmissionTimeout + TimeSpan.FromMilliseconds(1), },
        ];
        ConnectionAgreement[] valid =
        [
            new(),
            this.fixture.NetUnit.NetBase.DefaultAgreement,
            new() { MaxBlockSize = int.MaxValue, StreamBufferSize = int.MaxValue, MaxTransmissions = uint.MaxValue, MaxStreamLength = -1, },
            new() { MinimumConnectionRetentionMics = 0, },
            new() { MinimumConnectionRetentionMics = long.MaxValue, },
            new() { TransmissionTimeout = ConnectionAgreement.MaxTransmissionTimeout, },
        ];
        Assert.All(invalid, x => Assert.False(x.IsValid()));
        Assert.All(valid, x => Assert.True(x.IsValid()));

        // The server sends the agreement with its response to the handshake.
        var terminal = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, this.NetTerminal);
        var (address, endpoint) = this.CreateEndpoint("10.1.4.9");
        using var key = SeedKey.NewEncryption();
        Assert.All(invalid, x => Assert.Null(Prepare(x)));
        Assert.All(valid, x => Assert.NotNull(Prepare(x)));

        ClientConnection? Prepare(ConnectionAgreement agreement)
        {
            var request = new ConnectPacket(key.GetEncryptionPublicKey(), Alternative.PublicKey.GetHashCode(), default);
            return terminal.PrepareClientSide(new NetNode(address, Alternative.PublicKey), endpoint, key, Alternative.PublicKey, request, new ConnectPacketResponse(agreement, endpoint));
        }
    }

    [Fact]
    public async Task ListNodesAreUsedAgain()
    {
        var (terminal, connection) = this.CreateTrackedConnection("10.1.4.10");
        var sender = this.CreateSender();
        var transmission = new SendTransmission(connection, 42); // Nothing to send.
        try
        {
            connection.AddSend(transmission);
            var (connectionNode, transmissionNode) = (connection.SendNode, transmission.SendNode);
            Assert.NotNull(connectionNode);
            Assert.NotNull(transmissionNode);
            for (var i = 0; i < 2; i++)
            {
                PrepareSender(sender);
                terminal.ProcessSend(sender);
                Assert.Empty(terminal.SendList);
                Assert.Empty(connection.SendList);

                connection.AddSend(transmission);
                connection.AddSend(transmission);
                Assert.Same(connectionNode, connection.SendNode);
                Assert.Same(transmissionNode, transmission.SendNode);
                Assert.Same(connection, Assert.Single(terminal.SendList));
                Assert.Same(transmission, Assert.Single(connection.SendList));
            }
        }
        finally
        {
            sender.Stop();
            transmission.Dispose();
            await terminal.Terminate(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task ADisposedConnectionLeavesTheCongestedList()
    {
        var (terminal, connection) = this.CreateTrackedConnection("10.1.4.11");
        var sender = this.CreateSender();
        try
        {
            connection.CongestionControl = new BlockedCongestionControl();
            SendBlock(connection);
            PrepareSender(sender);
            terminal.ProcessSend(sender);
            Assert.Same(connection, Assert.Single(terminal.CongestedList));

            await terminal.Terminate(TestContext.Current.CancellationToken);
            Assert.True(connection.IsDisposed);
            PrepareSender(sender);
            terminal.ProcessSend(sender);
            Assert.Empty(terminal.CongestedList);
            Assert.Empty(terminal.SendList);
        }
        finally
        {
            sender.Stop();
        }
    }

    [Fact]
    public async Task TheSendLoopClosesAConnectionWithoutAnyResponse()
    {
        var (terminal, connection) = this.CreateTrackedConnection("10.1.4.12");
        var sender = this.CreateSender();
        try
        {
            var completion = new TaskCompletionSource<NetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var transmission = SendBlock(connection, completion);
            connection.LastEventMics = Mics.FastSystem - Mics.FromTimeSpan(connection.Agreement.TransmissionTimeout) - Mics.FromSeconds(1);
            PrepareSender(sender);
            terminal.ProcessSend(sender);
            Assert.True(connection.IsClosed);
            Assert.True(transmission.IsDisposed);
            Assert.Equal(NetResult.Closed, await completion.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Equal(0, connection.SendCount);
            Assert.Equal(0, connection.SendTransmissionsCount);
            Assert.Empty(terminal.SendList);
        }
        finally
        {
            sender.Stop();
            await terminal.Terminate(TestContext.Current.CancellationToken);
        }
    }

    private static void SetSilence(Connection connection, long mics)
        => SilenceField.SetValue(connection, Mics.FastSystem - mics);

    private static long GetSilenceStart(Connection connection)
        => (long)SilenceField.GetValue(connection)!;

    private static FieldInfo SilenceField
        => typeof(Connection).GetField("unansweredSinceMics", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static void Receive(Connection connection, Connection peer)
    {// A knock for a transmission that does not exist: it only shows that the peer is there.
        var frame = new byte[KnockFrame.Length];
        BitConverter.TryWriteBytes(frame, (ushort)FrameType.Knock);
        BitConverter.TryWriteBytes(frame.AsSpan(sizeof(ushort)), 42u);
        Assert.True(peer.CreatePacket(frame, out var packet));
        connection.ProcessReceive(packet);
        packet.Return();
    }

    private static SendTransmission SendBlock(ClientConnection connection, TaskCompletionSource<NetResult>? completion = null)
    {
        var transmission = connection.TryCreateSendTransmission();
        Assert.NotNull(transmission);
        var memory = BytePool.Default.Rent(16).AsMemory(0, 16);
        try
        {
            Assert.Equal(NetResult.Success, transmission.SendBlock(0, 1, memory, completion));
        }
        finally
        {
            memory.Return();
        }

        return transmission;
    }

    private static ServerConnection.GoshujinClass GetServerConnections(ConnectionTerminal terminal)
        => (ServerConnection.GoshujinClass)typeof(ConnectionTerminal).GetField("serverConnections", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(terminal)!;

    private static void Register(ConnectionTerminal terminal, ServerConnection connection)
    {
        var connections = GetServerConnections(terminal);
        using (connections.LockObject.EnterScope())
        {
            connection.Goshujin = connections;
        }
    }

    private static void PrepareSender(NetSender sender)
        => typeof(NetSender).GetMethod("Prepare", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sender, null);

    private NetSender CreateSender()
        => new(this.NetTerminal, this.fixture.NetUnit.NetBase, this.fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>().RootLogService.GetLogger<NetSender>());

    private (NetAddress Address, NetEndpoint Endpoint) CreateEndpoint(string ipAddress)
    {// Nothing answers at these addresses, and nothing is sent to them.
        var address = new NetAddress(IPAddress.Parse(ipAddress), 12345);
        Assert.True(this.NetTerminal.NetStats.TryCreateEndpoint(ref address, EndpointResolution.PreferIpv6, out var endpoint));
        return (address, endpoint);
    }

    private (ConnectionTerminal Terminal, ClientConnection Connection) CreateTrackedConnection(string ipAddress)
    {// No thread processes the terminal.
        var terminal = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, this.NetTerminal);
        var (address, endpoint) = this.CreateEndpoint(ipAddress);
        return (terminal, this.AddConnection(terminal, new NetNode(address, Alternative.PublicKey), endpoint, 1));
    }

    private ClientConnection AddConnection(ConnectionTerminal terminal, NetNode node, NetEndpoint endpoint, ulong connectionId)
    {
        var packets = new PacketTerminal(this.fixture.NetUnit.NetBase, this.NetTerminal, this.fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>().RootLogService.GetLogger<PacketTerminal>()); // Collects the close frames.
        var connection = new ClientConnection(packets, terminal, connectionId, node, endpoint);
        connection.Initialize(new ConnectionAgreement(), new byte[Connection.EmbryoSize]);
        var connections = (ClientConnection.GoshujinClass)typeof(ConnectionTerminal).GetField("clientConnections", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(terminal)!;
        using (connections.LockObject.EnterScope())
        {
            connection.IncrementOpenCount();
            connection.Goshujin = connections;
        }

        return connection;
    }

    private void ForgetServerConnection(ulong connectionId)
    {
        var connections = GetServerConnections(this.fixture.NetUnit.Alternative!.ConnectionTerminal);
        ServerConnection? connection;
        using (connections.LockObject.EnterScope())
        {
            Assert.True(connections.ConnectionIdChain.TryGetValue(connectionId, out connection));
            connection.Goshujin = null;
        }

        connection.ChangeStateInternal(Connection.State.Disposed);
        connection.CloseAllTransmission();
    }

    private sealed class DisposableKey : IDisposable
    {
        private readonly SeedKey seedKey = SeedKey.NewEncryption();

        public DisposableKey()
            => this.PublicKey = this.seedKey.GetEncryptionPublicKey();

        public EncryptionPublicKey PublicKey { get; }

        public void Dispose()
            => this.seedKey.Dispose();
    }

    private sealed class BlockedCongestionControl : ICongestionControl
    {
        public Lock SyncObject { get; } = new();

        public int NumberInFlight => 0;

        public bool IsCongested => true;

        public bool Process(NetSender netSender, long elapsedMics, double elapsedMilliseconds) => true;

        public void AddInFlight(SendGene sendGene, int additional)
        {
        }

        public void RemoveInFlight(SendGene sendGene, bool ack)
        {
        }

        public void ReportDelivered(SendGene sendGene)
        {
        }

        public void LossDetected(SendGene sendGene)
        {
        }

        public void AddRtt(int rttMics)
        {
        }
    }
}
