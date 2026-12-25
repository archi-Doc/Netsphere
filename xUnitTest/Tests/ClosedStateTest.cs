// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Net;
using System.Reflection;
using Arc.Collections;
using Arc.Unit;
using Microsoft.Extensions.DependencyInjection;
using Netsphere;
using Netsphere.Core;
using Netsphere.Crypto;
using Netsphere.Packet;
using Netsphere.Relay;
using Xunit;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// Operations that come too late, and packets that nobody can use: they return their result and their memory, and leave nothing behind.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class ClosedStateTest
{
    private const uint TransmissionId = 77;
    private const int EncryptionPublicKeySize = 32;

    private readonly NetFixture fixture;

    public ClosedStateTest(NetFixture fixture) => this.fixture = fixture;

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    private NetTerminal NetTerminal => this.fixture.NetUnit.NetTerminal;

    #region Connections

    [Fact]
    public async Task AClosedConnectionEndsEveryOperation()
    {
        using var connection = this.CreateConnection();
        var block = connection.TryCreateSendTransmission()!;
        var unusedStream = connection.TryCreateSendTransmission()!;
        var (result, stream) = connection.SendStream(10_000);
        Assert.Equal(NetResult.Success, result);
        var streamTransmission = stream!.SendTransmission;
        var receive = connection.TryCreateReceiveTransmission(TransmissionId + 1, new TaskCompletionSource<NetResponse>())!;

        connection.ChangeStateInternal(Connection.State.Closed);
        Assert.Null(connection.TryCreateSendTransmission());
        Assert.Equal(NetResult.Closed, SendBlock(block, 100));
        Assert.Equal(NetResult.Closed, unusedStream.SendStream(100));
        Assert.False(streamTransmission.TrySendControl(stream, DataControl.Cancel));
        Assert.Equal(NetResult.Closed, await stream.Send(new byte[10], CancellationToken));
        Assert.Equal(NetResult.Closed, await streamTransmission.Wait(new TaskCompletionSource<NetResult>().Task, -1, CancellationToken));
        Assert.Equal(NetResult.Closed, (await receive.Wait(new TaskCompletionSource<NetResponse>().Task, -1, CancellationToken)).Result);
        Assert.Equal(NetResult.Closed, connection.SendStream(100).Result);
        Assert.Equal(NetResult.Closed, (await connection.SendAndReceive<int, int>(1, 0, CancellationToken)).Result);
    }

    [Fact]
    public async Task ATransmissionThatHasEndedDoesNotSendAgain()
    {
        using var connection = this.CreateConnection();
        var (result, stream) = connection.SendStream(4);
        Assert.Equal(NetResult.Success, result);
        var transmission = stream!.SendTransmission;
        Assert.Equal(NetResult.Success, await stream.Send(new byte[4], CancellationToken)); // Everything that was announced.
        Assert.Equal(NetTransmissionMode.StreamCompleted, transmission.Mode);

        // While the genes are in flight.
        Assert.Equal(NetResult.Success, await stream.Send(default, CancellationToken));
        Assert.False(transmission.TrySendControl(stream, DataControl.Complete));

        // After the acknowledgement, which releases the transmission.
        using (GetField<SendTransmission.GoshujinClass>(connection, "sendTransmissions").LockObject.EnterScope())
        {
            transmission.ProcessReceive_AckBlock(int.MaxValue, transmission.GeneSerialMax, [], 0);
        }

        Assert.True(transmission.IsDisposed);
        Assert.Equal(NetResult.Success, await stream.Send(default, CancellationToken)); // Still nothing to send.
        Assert.False(transmission.TrySendControl(stream, DataControl.Complete));
        Assert.Equal(NetResult.Closed, transmission.SendStream(4));
        Assert.Equal(NetResult.Closed, SendBlock(transmission, 4));
        Assert.False(transmission.ProcessReceive_AckBurst());
        transmission.ProcessReceive_AckBlock(int.MaxValue, 1, [], 0); // A copy of the acknowledgement.

        // The end of the stream waits for the response of the server, which does not exist here, until the connection closes.
        var completion = stream.Complete(CancellationToken);
        Assert.False(completion.IsCompleted);
        connection.ChangeStateInternal(Connection.State.Closed);
        Assert.Equal(NetResult.Closed, await completion.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken));
    }

    [Fact]
    public void ADisposedOppositeConnectionIsReplaced()
    {
        using var client = this.CreateConnection();
        var server = client.PrepareBidirectionalConnection();
        Assert.Same(server, client.PrepareBidirectionalConnection());

        server.ChangeStateInternal(Connection.State.Disposed);
        var nextServer = client.PrepareBidirectionalConnection();
        Assert.NotSame(server, nextServer);
        Assert.Null(server.Goshujin);
        Assert.Same(nextServer, client.BidirectionalConnection);

        // The other direction.
        client.ChangeStateInternal(Connection.State.Disposed);
        var nextClient = nextServer.PrepareBidirectionalConnection();
        Assert.NotSame(client, nextClient);
        Assert.Same(nextClient, nextServer.BidirectionalConnection);
        Assert.Same(nextServer, nextClient.BidirectionalConnection);
        nextClient.ChangeStateInternal(Connection.State.Closed);
        nextServer.ChangeStateInternal(Connection.State.Closed);
        Assert.Throws<ObjectDisposedException>(() => nextServer.PrepareBidirectionalConnection());
        Assert.Throws<ObjectDisposedException>(() => nextClient.PrepareBidirectionalConnection());
    }

    [Fact]
    public void AConnectionThatClosesWhileItsOppositeSideIsCreatedKeepsNone()
    {// The application creates the context of the opposite side, and the connection can close in the meantime.
        using var client = this.CreateConnection();
        var netBase = this.fixture.NetUnit.NetBase;
        var newServerContext = netBase.NewServerConnectionContext;
        netBase.NewServerConnectionContext = x =>
        {
            client.ChangeStateInternal(Connection.State.Closed);
            return new(x);
        };

        try
        {
            Assert.Throws<ObjectDisposedException>(() => client.PrepareBidirectionalConnection());
        }
        finally
        {
            netBase.NewServerConnectionContext = newServerContext;
        }

        Assert.Null(client.BidirectionalConnection);
        Assert.Empty(GetField<ServerConnection.GoshujinClass>(client.ConnectionTerminal, "serverConnections"));

        // The other direction.
        client.ChangeStateInternal(Connection.State.Open);
        var server = client.PrepareBidirectionalConnection();
        client.ChangeStateInternal(Connection.State.Disposed); // It is replaced.
        var newClientContext = netBase.NewClientConnectionContext;
        netBase.NewClientConnectionContext = x =>
        {
            server.ChangeStateInternal(Connection.State.Closed);
            return new(x);
        };

        try
        {
            Assert.Throws<ObjectDisposedException>(() => server.PrepareBidirectionalConnection());
        }
        finally
        {
            netBase.NewClientConnectionContext = newClientContext;
        }

        Assert.Null(server.BidirectionalConnection);
    }

    [Fact]
    public async Task ATerminatedTerminalDoesNotConnect()
    {
        var terminal = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, this.NetTerminal);
        await terminal.Terminate(CancellationToken);
        Assert.Null(await terminal.Connect(Alternative.NetNode, Connection.ConnectMode.ReuseIfAvailable, 0, EndpointResolution.Ipv4));

        // A handshake that arrives now creates nothing.
        var endpoint = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 12345));
        var request = new ConnectPacket(SeedKey.NewEncryption().GetEncryptionPublicKey(), this.NetTerminal.NodePublicKey.GetHashCode(), default);
        Assert.False(terminal.PrepareServerSide(endpoint, request, new ConnectPacketResponse(new ConnectionAgreement(), endpoint), 0));
    }

    [Fact]
    public void AKeyThatCannotBeAgreedOnCreatesNoConnection()
    {
        var terminal = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, this.NetTerminal);
        var endpoint = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 12345));
        var weakKey = new EncryptionPublicKey(new byte[EncryptionPublicKeySize]); // Every secret key leads to the same shared secret.
        var request = new ConnectPacket(weakKey, this.NetTerminal.NodePublicKey.GetHashCode(), default);
        Assert.False(terminal.PrepareServerSide(endpoint, request, new ConnectPacketResponse(new ConnectionAgreement(), endpoint), 0));
        Assert.Empty(GetField<ServerConnection.GoshujinClass>(terminal, "serverConnections"));
    }

    [Fact]
    public async Task TheServerCanCloseAConnection()
    {
        using var connection = await this.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);
        var servers = GetField<ServerConnection.GoshujinClass>(this.fixture.NetUnit.Alternative!.ConnectionTerminal, "serverConnections");
        ServerConnection server;
        using (servers.LockObject.EnterScope())
        {
            server = servers.ConnectionIdChain.FindFirst(connection.ConnectionId)!;
        }

        Assert.NotNull(server);
        server.Close();
        Assert.True(server.IsClosedOrDisposed);
        Assert.True(SpinWait.SpinUntil(() => connection.IsClosedOrDisposed, TimeSpan.FromSeconds(30))); // The client is told.
        Assert.Equal(NetResult.Closed, (await connection.SendAndReceive<int, int>(1, 0, CancellationToken)).Result);
    }

    #endregion

    #region Genes

    [Fact]
    public async Task AGeneBehindTheEndOfAReceivedBlockIsIgnored()
    {
        const int Genes = 5;
        using var connection = this.CreateConnection();
        var completion = new TaskCompletionSource<NetResponse>();
        var transmission = connection.TryCreateReceiveTransmission(TransmissionId, completion)!;
        var first = new byte[12 + FirstGeneFrame.MaxGeneLength];
        transmission.SetState_Receiving(Genes);
        Assert.Equal(NetTransmissionMode.Block, transmission.Mode);
        Receive(0, first);
        for (var i = 1; i < Genes; i++)
        {
            Receive(i, new byte[FollowingGeneFrame.MaxGeneLength]);
        }

        Assert.True(completion.Task.IsCompletedSuccessfully);
        var response = await completion.Task;
        Assert.Equal(NetResult.Success, response.Result);
        Assert.Equal(FirstGeneFrame.MaxGeneLength + ((Genes - 1) * FollowingGeneFrame.MaxGeneLength), response.Received.Length);
        response.Return();
        Assert.Equal(NetTransmissionMode.Disposed, transmission.Mode);
        Assert.Equal([0, 1, 2, 3, 4], transmission.AckGene!); // Nobody sends the acknowledgements here.

        // A gene that arrives again is acknowledged once more, because its acknowledgement may have been lost. The block has no gene behind its end.
        Receive(Genes, new byte[FollowingGeneFrame.MaxGeneLength]);
        Assert.Equal([0, 1, 2, 3, 4], transmission.AckGene!);
        Receive(Genes - 1, new byte[FollowingGeneFrame.MaxGeneLength]);
        Assert.Equal([0, 1, 2, 3, 4, 4], transmission.AckGene!);

        void Receive(int position, byte[] data)
        {
            var memory = BytePool.Default.Rent(data.Length).AsMemory(0, data.Length);
            data.CopyTo(memory.Span);
            transmission.ProcessReceive_Gene(DataControl.Valid, position, memory);
            memory.Return();
        }
    }

    #endregion

    #region Packets

    [Fact]
    public void AStoppedPacketTerminalReturnsThePackets()
    {
        var packets = new PacketTerminal(this.fixture.NetUnit.NetBase, this.NetTerminal, this.fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>().RootLogService.GetLogger<PacketTerminal>());
        var endpoint = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 12345));
        packets.Stop();

        foreach (var response in new[] { null, new TaskCompletionSource<NetResponse>(), })
        {
            PacketTerminal.CreatePacket(1, new PingPacket("late"), out var packet);
            var owner = packet.Owner!;
            Assert.Equal(NetResult.Closed, packets.SendPacketWithoutRelay(endpoint, packet, response));
            Assert.Equal(0, owner.ReferenceCount);
        }

        Assert.Empty(PacketTerminalAccess.GetPackets(packets));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(PacketHeader.Length - 1)]
    [InlineData(NetConstants.MaxPacketLength + 1)]
    public void APacketOfAnImpossibleLengthIsIgnored(int length)
    {
        var endpoint = new IPEndPoint(IPAddress.Loopback, 12345);
        var array = BytePool.Default.Rent(NetConstants.MaxPacketLength + 1);
        try
        {
            this.NetTerminal.PacketTerminal.ProcessReceive(new(0, endpoint), 0, false, 0, (ushort)PacketType.Ping, array.AsMemory(0, length), Mics.FastSystem);
            this.NetTerminal.ProcessReceive(endpoint, array, length);
            Assert.Equal(1, array.ReferenceCount);
        }
        finally
        {
            array.Return();
        }
    }

    [Fact]
    public async Task ARelayedPacketNeedsAnAddressOfTheRequestedFamily()
    {
        await this.AddRelay();
        try
        {
            var ipv4 = Alternative.NetNode; // It has only an IPv4 address.
            Assert.False(ipv4.Address.IsValidIpv6);
            var packets = this.NetTerminal.PacketTerminal;
            Assert.Equal(NetResult.NoNetwork, (await packets.SendAndReceive<PingPacket, PingPacketResponse>(ipv4.Address, new("relay"), 1, CancellationToken, EndpointResolution.Ipv6)).Result);
            Assert.Null(await this.NetTerminal.Connect(ipv4, Connection.ConnectMode.NoReuse, 1, EndpointResolution.Ipv6));
            using (var connection = await this.NetTerminal.Connect(ipv4, Connection.ConnectMode.NoReuse, 1, EndpointResolution.Ipv4))
            {// It also opens the relay for the replies of the node.
                Assert.NotNull(connection);
                Assert.Equal(1, connection.MinimumNumberOfRelays);
            }

            Assert.Equal(NetResult.Success, (await packets.SendAndReceive<PingPacket, PingPacketResponse>(ipv4.Address, new("relay"), 1, CancellationToken, EndpointResolution.Ipv4)).Result);

            // Something that the relay did not encrypt arrives from its address, short and long.
            var relay = this.NetTerminal.OutgoingCircuit.RelayKey.FirstEndpoint;
            foreach (var length in new[] { PacketHeader.Length, RelayHeader.RelayIdLength + RelayHeader.Length, 200, })
            {
                var array = BytePool.Default.Rent(NetConstants.MaxPacketLength);
                array.Array.AsSpan().Clear();
                BitConverter.TryWriteBytes(array.Array, relay.RelayId); // The source of a packet of the relay.
                array.Array[length - 1] = 1;
                this.NetTerminal.ProcessReceive(relay.EndPoint!, array, length);
                Assert.Equal(1, array.ReferenceCount);
                array.Return();
            }

            Assert.Equal(NetResult.Success, (await packets.SendAndReceive<PingPacket, PingPacketResponse>(ipv4.Address, new("relay"), 1, CancellationToken, EndpointResolution.Ipv4)).Result);
        }
        finally
        {
            await this.NetTerminal.OutgoingCircuit.Close();
        }
    }

    #endregion

    private static NetResult SendBlock(SendTransmission transmission, int length)
    {
        var memory = BytePool.Default.Rent(length).AsMemory(0, length);
        try
        {
            return transmission.SendBlock(0, 1, memory, default);
        }
        finally
        {
            memory.Return();
        }
    }

    private static T GetField<T>(object instance, string name)
    {
        for (var type = instance.GetType(); type is not null; type = type.BaseType)
        {
            if (type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) is { } field)
            {
                return (T)field.GetValue(instance)!;
            }
        }

        throw new MissingFieldException(instance.GetType().Name, name);
    }

    private ClientConnection CreateConnection()
    {// No thread sends the acknowledgements and genes of this terminal.
        var terminal = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, this.NetTerminal);
        var connection = new ClientConnection(this.NetTerminal.PacketTerminal, terminal, 12345, Alternative.NetNode, new(0, new IPEndPoint(IPAddress.Loopback, 12345)));
        connection.Initialize(new ConnectionAgreement() { MaxStreamLength = 1_000_000, }, new byte[Connection.EmbryoSize]);
        return connection;
    }

    private async Task AddRelay()
    {// The alternative terminal becomes the first relay of the outgoing circuit. The caller closes the circuit.
        var seedKey = SeedKey.NewSignature();
        Assert.IsType<CertificateRelayControl>(this.NetTerminal.RelayControl).SetCertificatePublicKey(seedKey.GetSignaturePublicKey());
        var circuit = this.NetTerminal.OutgoingCircuit;
        using var connection = await this.NetTerminal.ConnectForRelay(Alternative.NetNode, false, 0);
        Assert.NotNull(connection);
        var block = circuit.NewAssignRelayBlock();
        var token = new CertificateToken<AssignRelayBlock>(block);
        connection.SignWithSalt(token, seedKey);
        var assignment = await connection.SendAndReceive<CertificateToken<AssignRelayBlock>, AssignRelayResponse>(token, 0, CancellationToken);
        Assert.Equal(NetResult.Success, assignment.Result);
        Assert.Equal(RelayResult.Success, await circuit.AddRelay(block, assignment.Value!, connection));
    }
}
