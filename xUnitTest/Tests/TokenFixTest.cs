// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Net;
using System.Reflection;
using Arc.Crypto;
using Netsphere;
using Netsphere.Core;
using Netsphere.Crypto;
using Netsphere.Packet;
using Tinyhand;
using Xunit;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// Covers the tokens that are signed for a connection: a token is valid in one direction of a bidirectional connection only, and every signing helper gives the same result.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class TokenFixTest
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    private readonly NetFixture fixture;

    public TokenFixTest(NetFixture fixture) => this.fixture = fixture;

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public void ATokenIsValidInOneDirectionOfABidirectionalConnection()
    {
        using var pair = new BidirectionalPair(this.fixture);
        using var key = SeedKey.NewSignature();

        // The relays derive their nonces from this value, so it stays the same on every side. Only the salt of the tokens depends on the direction.
        var salt = BitConverter.ToUInt64(pair.Embryo, 8);
        Assert.All<Connection>([pair.Client, pair.Server, pair.OppositeServer, pair.OppositeClient], x => Assert.Equal(salt, x.EmbryoSalt));

        // Every helper that signs for a connection.
        AssertBoundToTheDirection(pair, x => AuthenticationToken.CreateAndSign(key, x));
        AssertBoundToTheDirection(pair, x => CertificateToken<ConnectionAgreement>.CreateAndSign(new(), key, x));
        AssertBoundToTheDirection(pair, x =>
        {
            var token = AuthenticationToken.UnsafeConstructor();
            x.SignWithSalt(token, key);
            return token;
        });
        AssertBoundToTheDirection(pair, x =>
        {
            var token = new CertificateToken<ConnectionAgreement>(new());
            NetHelper.Sign(key, token, x);
            return token;
        });
    }

    [Fact]
    public void ASignatureThatIsBoundToTheEmbryoSaltByHandHasNoDirection()
    {// As documented: only the helpers that take a connection bind a token to the direction.
        using var pair = new BidirectionalPair(this.fixture);
        using var key = SeedKey.NewSignature();
        var token = AuthenticationToken.UnsafeConstructor();
        Assert.True(key.SignWithSalt(token, pair.OppositeClient.EmbryoSalt)); // The server signs for its requests.

        // Verified by hand, it is valid in both directions.
        Assert.True(token.ValidateAndVerify(pair.OppositeServer.EmbryoSalt));
        Assert.True(token.ValidateAndVerify(pair.Server.EmbryoSalt));

        // For the helpers it is a token of the client, so it does not match them on the opposite side.
        Assert.False(pair.OppositeServer.ValidateAndVerifyWithSalt(token));
        Assert.False(token.ValidateAndVerify(pair.OppositeServer));
        Assert.True(pair.Server.ValidateAndVerifyWithSalt(token));
    }

    [Fact]
    public async Task TheServerCannotAuthenticateWithTheTokenOfTheClient()
    {
        using var client = await this.Connect();
        var oppositeServer = client.PrepareBidirectionalConnection(); // This node accepts requests of the server.
        using var key = SeedKey.NewSignature();
        var token = AuthenticationToken.CreateAndSign(key, client);
        Assert.Equal(NetResult.Success, await client.SetAuthenticationToken(token).WaitAsync(WaitLimit, TestToken));

        // The server has the token now.
        var server = this.FindServer(client);
        var received = server.GetContext().AuthenticationToken;
        Assert.NotNull(received);
        Assert.True(token.Equals(received));

        // It sends the token back, to be taken for the owner of the key.
        var oppositeClient = server.PrepareBidirectionalConnection();
        Assert.Equal(NetResult.InvalidData, await oppositeClient.SetAuthenticationToken(received).WaitAsync(WaitLimit, TestToken));
        Assert.Null(oppositeServer.GetContext().AuthenticationToken);
        Assert.False(oppositeClient.GetContext().IsAuthenticationTokenSet);

        // With its own key and a token for its own direction, it is authenticated.
        using var serverKey = SeedKey.NewSignature();
        var serverToken = AuthenticationToken.CreateAndSign(serverKey, oppositeClient);
        Assert.Equal(NetResult.Success, await oppositeClient.SetAuthenticationToken(serverToken).WaitAsync(WaitLimit, TestToken));
        Assert.True(serverToken.Equals(oppositeServer.GetContext().AuthenticationToken));
        Assert.True(token.Equals(server.GetContext().AuthenticationToken)); // The identity of the client is unchanged.
    }

    [Fact]
    public async Task TheClientCannotAuthenticateWithTheTokenOfTheServer()
    {
        using var client = await this.Connect();
        var oppositeServer = client.PrepareBidirectionalConnection();
        var server = this.FindServer(client);
        var oppositeClient = server.PrepareBidirectionalConnection();

        // The server authenticates to the client.
        using var serverKey = SeedKey.NewSignature();
        var serverToken = AuthenticationToken.CreateAndSign(serverKey, oppositeClient);
        Assert.Equal(NetResult.Success, await oppositeClient.SetAuthenticationToken(serverToken).WaitAsync(WaitLimit, TestToken));
        var received = oppositeServer.GetContext().AuthenticationToken;
        Assert.NotNull(received);
        Assert.True(serverToken.Equals(received));

        // The client sends the token back, to be taken for the owner of the key.
        Assert.Equal(NetResult.InvalidData, await client.SetAuthenticationToken(received).WaitAsync(WaitLimit, TestToken));
        Assert.Null(server.GetContext().AuthenticationToken);
        Assert.False(client.GetContext().IsAuthenticationTokenSet);
    }

    [Fact]
    public void AnAuthenticationRequestThatIsSentBackToItsSenderIsRejected()
    {// The transport does not detect that someone sends a datagram back to its sender, so the token must not be valid in the other direction.
        using var pair = new BidirectionalPair(this.fixture);
        using var key = SeedKey.NewSignature();
        var server = pair.OppositeServer;
        var servers = (ServerConnection.GoshujinClass)typeof(ConnectionTerminal).GetField("serverConnections", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pair.Terminal)!;
        using (servers.LockObject.EnterScope())
        {
            server.Goshujin = servers;
        }

        try
        {
            // The node authenticates to its peer, and the datagram comes back from the address of the peer.
            var token = AuthenticationToken.CreateAndSign(key, pair.Client);
            ReceiveAuthenticationRequest(pair, pair.Client, 7, token);
            Assert.True(SpinWait.SpinUntil(() => server.SendTransmissionsCount == 1, WaitLimit)); // Answered
            Assert.Null(server.GetContext().AuthenticationToken);

            // A request of the peer itself is accepted.
            token = AuthenticationToken.CreateAndSign(key, pair.OppositeClient);
            ReceiveAuthenticationRequest(pair, pair.OppositeClient, 8, token);
            Assert.True(SpinWait.SpinUntil(() => server.SendTransmissionsCount == 2, WaitLimit));
            Assert.True(token.Equals(server.GetContext().AuthenticationToken));
        }
        finally
        {
            server.CloseAllTransmission();
            using (servers.LockObject.EnterScope())
            {// Without its owner, the connection does not send a close frame when it is disposed.
                server.Goshujin = null;
            }
        }
    }

    [Fact]
    public void AConnectionThatIsCreatedAgainFromItsOppositeSideHasTheFirstDirection()
    {// PrepareBidirectionalConnection() creates the other side from the connection it is called with. That one can be the opposite side, when the first connection was released and the peer still uses the connection.
        using var pair = new BidirectionalPair(this.fixture);
        using var key = SeedKey.NewSignature();

        // The node that connected creates its client connection again. Its requests arrive at the server connection that the peer has had from the start.
        using var client = new ClientConnection(pair.OppositeServer);
        var token = AuthenticationToken.CreateAndSign(key, client);
        Assert.Equal(pair.Client.EmbryoSalt, token.Salt);
        Assert.True(pair.Server.ValidateAndVerifyWithSalt(token));
        Assert.False(pair.OppositeServer.ValidateAndVerifyWithSalt(token)); // The peer sends it back.

        // The node that accepted creates its server connection again. It receives the requests of the first client connection.
        using var server = new ServerConnection(pair.OppositeClient);
        Assert.True(server.ValidateAndVerifyWithSalt(token));
        Assert.True(server.ValidateAndVerifyWithSalt(AuthenticationToken.CreateAndSign(key, pair.Client)));
        Assert.False(server.ValidateAndVerifyWithSalt(AuthenticationToken.CreateAndSign(key, pair.OppositeClient))); // Its own token for the other direction.

        // The opposite side of such a connection carries the requests of the node that accepted, as the first one.
        using var oppositeServer = new ServerConnection(client);
        var oppositeToken = AuthenticationToken.CreateAndSign(key, pair.OppositeClient);
        Assert.Equal(BitConverter.ToUInt64(pair.Embryo, 24), oppositeToken.Salt);
        Assert.True(oppositeServer.ValidateAndVerifyWithSalt(oppositeToken));
        Assert.False(oppositeServer.ValidateAndVerifyWithSalt(token));
    }

    [Fact]
    public async Task ATokenIsAcceptedWhenTheOppositeSideCreatesTheClientConnectionAgain()
    {// A node has released its client connection, while the connection for the requests of the peer is still open.
        using var first = await this.Connect();
        var oppositeServer = first.PrepareBidirectionalConnection();
        var server = this.FindServer(first);
        Release(first);

        // The new client connection takes the place of the first one, and the peer does not notice the change.
        using var client = oppositeServer.PrepareBidirectionalConnection();
        Assert.NotSame(first, client);
        using var key = SeedKey.NewSignature();
        var token = AuthenticationToken.CreateAndSign(key, client);
        Assert.Equal(NetResult.Success, await client.SetAuthenticationToken(token).WaitAsync(WaitLimit, TestToken));
        Assert.True(token.Equals(server.GetContext().AuthenticationToken));

        // It is still the direction of the client: the peer cannot send the token back.
        var oppositeClient = server.PrepareBidirectionalConnection();
        Assert.Equal(NetResult.InvalidData, await oppositeClient.SetAuthenticationToken(token).WaitAsync(WaitLimit, TestToken));
        Assert.Null(oppositeServer.GetContext().AuthenticationToken);
    }

    [Fact]
    public void TheSigningHelpersGiveTheSameResult()
    {
        using var pair = new BidirectionalPair(this.fixture);
        using var key = SeedKey.NewSignature();
        var connection = pair.Client;
        var salt = connection.EmbryoSalt;

        // Signed for the connection, verified with the salt.
        var token = AuthenticationToken.UnsafeConstructor();
        NetHelper.Sign(key, token, connection);
        AssertSigned(token);
        Assert.True(token.ValidateAndVerify(salt));
        Assert.False(token.ValidateAndVerify(salt + 1));

        token = AuthenticationToken.UnsafeConstructor();
        connection.SignWithSalt(token, key);
        AssertSigned(token);
        Assert.True(token.ValidateAndVerify(salt));

        // Signed with the salt, verified for the connection.
        token = AuthenticationToken.UnsafeConstructor();
        Assert.True(key.SignWithSalt(token, salt));
        AssertSigned(token);
        Assert.True(connection.ValidateAndVerifyWithSalt(token));
        Assert.True(token.ValidateAndVerify(pair.Server));
        Assert.True(key.SignWithSalt(token, salt + 1));
        Assert.False(connection.ValidateAndVerifyWithSalt(token));

        // Signed without a salt: the salt of the object is kept, and it is signed.
        token = AuthenticationToken.UnsafeConstructor();
        token.Salt = salt;
        NetHelper.Sign(key, token);
        AssertSigned(token);
        Assert.True(connection.ValidateAndVerifyWithSalt(token));
        token.Salt++;
        Assert.False(token.ValidateAndVerify(salt + 1));

        void AssertSigned(AuthenticationToken x)
        {
            Assert.Equal(key.GetSignaturePublicKey(), x.PublicKey);
            Assert.NotEqual(0L, x.SignedMics);
            Assert.Equal(CryptoSign.SignatureSize, x.Signature.Length);
            Assert.Equal(salt, x.Salt);
        }
    }

    [Fact]
    public void ATokenIsNotValidForTheNewSaltWhenSigningFails()
    {// The salt is set before the key is used. It is a part of the signed data, so the former signature does not fit the new salt.
        using var pair = new BidirectionalPair(this.fixture);
        var key = SeedKey.NewSignature();
        var token = AuthenticationToken.UnsafeConstructor();
        Assert.True(key.SignWithSalt(token, 1));
        Assert.True(token.ValidateAndVerify(1));

        key.Dispose(); // The key cannot sign anymore.
        Assert.Throws<InvalidOperationException>(() => key.SignWithSalt(token, 2));
        Assert.Equal(2UL, token.Salt); // Every helper sets the salt first, as the one that takes a connection has always done.
        Assert.False(token.ValidateAndVerify(2));
        Assert.False(token.ValidateAndVerify(1)); // The object is not valid for the former salt either.

        Assert.Throws<InvalidOperationException>(() => NetHelper.Sign(key, token, pair.Client));
        Assert.Equal(pair.Client.EmbryoSalt, token.Salt);
        Assert.False(pair.Server.ValidateAndVerifyWithSalt(token));

        Assert.Throws<InvalidOperationException>(() => pair.OppositeClient.SignWithSalt(token, key));
        Assert.Equal(BitConverter.ToUInt64(pair.Embryo, 24), token.Salt);
        Assert.False(pair.OppositeServer.ValidateAndVerifyWithSalt(token));
    }

    private static void AssertBoundToTheDirection<T>(BidirectionalPair pair, Func<Connection, T> sign)
        where T : ITinyhandSerializable<T>, ISignAndVerify
    {
        // The requests of the client: signed with its connection, and verified by the server connection that receives them.
        var token = sign(pair.Client);
        Assert.Equal(pair.Client.EmbryoSalt, token.Salt); // As in the versions before the tokens were bound to the direction.
        Assert.True(pair.Server.ValidateAndVerifyWithSalt(token));
        Assert.True(token.ValidateAndVerify(pair.Server));
        Assert.False(pair.OppositeServer.ValidateAndVerifyWithSalt(token)); // The server sends it back.
        Assert.False(token.ValidateAndVerify(pair.OppositeServer));
        Assert.False(pair.OppositeClient.ValidateAndVerifyWithSalt(token));

        // The requests of the server, in the opposite direction of the same connection.
        token = sign(pair.OppositeClient);
        Assert.Equal(BitConverter.ToUInt64(pair.Embryo, 24), token.Salt);
        Assert.True(pair.OppositeServer.ValidateAndVerifyWithSalt(token));
        Assert.True(token.ValidateAndVerify(pair.OppositeServer));
        Assert.False(pair.Server.ValidateAndVerifyWithSalt(token)); // The client sends it back.
        Assert.False(token.ValidateAndVerify(pair.Server));
        Assert.False(pair.Client.ValidateAndVerifyWithSalt(token));
    }

    private static void ReceiveAuthenticationRequest(BidirectionalPair pair, ClientConnection sender, uint transmissionId, AuthenticationToken token)
    {// The datagram of ClientConnection.SetAuthenticationToken(): a block of one gene. It arrives at the node that owns pair.Terminal.
        Assert.True(NetHelper.TrySerialize(token, out var block));
        var frame = new byte[FirstGeneFrame.Length + block.Length];
        BitConverter.TryWriteBytes(frame, (ushort)FrameType.FirstGene);
        BitConverter.TryWriteBytes(frame.AsSpan(4), transmissionId);
        BitConverter.TryWriteBytes(frame.AsSpan(8), (ushort)DataControl.Valid);
        BitConverter.TryWriteBytes(frame.AsSpan(14), 1); // The number of genes
        BitConverter.TryWriteBytes(frame.AsSpan(22), ConnectionAgreement.AuthenticationTokenId); // The data kind before it is 0 (block).
        block.Span.CopyTo(frame.AsSpan(FirstGeneFrame.Length));
        block.Return();

        Assert.True(sender.CreatePacket(frame, out var packet));
        try
        {
            pair.Terminal.ProcessReceive(pair.OppositeServer.DestinationEndpoint, false, (ushort)PacketType.Protected, packet);
        }
        finally
        {
            packet.Return();
        }
    }

    private static void Release(ClientConnection connection)
    {// As ConnectionTerminal.Clean() releases a client connection that has been closed for a while. It does not touch the opposite side.
        var clients = (ClientConnection.GoshujinClass)typeof(ConnectionTerminal).GetField("clientConnections", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connection.ConnectionTerminal)!;
        using (clients.LockObject.EnterScope())
        {
            connection.CloseAllTransmission();
            connection.ChangeStateInternal(Connection.State.Disposed);
            connection.Goshujin = null;
        }
    }

    private async Task<ClientConnection> Connect()
    {
        var connection = await this.fixture.NetUnit.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);
        return connection;
    }

    private ServerConnection FindServer(ClientConnection client)
    {// The server side of the connection, which belongs to the other terminal of the process.
        var terminal = this.fixture.NetUnit.Alternative!.ConnectionTerminal;
        var servers = (ServerConnection.GoshujinClass)typeof(ConnectionTerminal).GetField("serverConnections", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(terminal)!;
        using (servers.LockObject.EnterScope())
        {
            Assert.True(servers.ConnectionIdChain.TryGetValue(client.ConnectionId, out var server));
            return server;
        }
    }

    /// <summary>
    /// The four connections of a bidirectional connection, without a network. They share the embryo, as after a handshake.
    /// </summary>
    private sealed class BidirectionalPair : IDisposable
    {
        public BidirectionalPair(NetFixture fixture)
        {
            for (var i = 0; i < this.Embryo.Length; i++)
            {// Every part of the embryo differs, as in a real connection.
                this.Embryo[i] = (byte)(i + 1);
            }

            // The terminals do not run, so nothing is sent or cleaned meanwhile.
            var netTerminal = fixture.NetUnit.NetTerminal;
            this.Terminal = new ConnectionTerminal(fixture.NetUnit.ServiceProvider, netTerminal);
            var peerTerminal = new ConnectionTerminal(fixture.NetUnit.ServiceProvider, netTerminal);
            var connectionId = BitConverter.ToUInt64(this.Embryo);
            var endpoint = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 12345));
            var node = new NetNode(new NetAddress(endpoint), Alternative.PublicKey);

            // The node that connected.
            this.Client = new ClientConnection(netTerminal.PacketTerminal, this.Terminal, connectionId, node, endpoint);
            this.Client.Initialize(new(), this.Embryo);
            this.OppositeServer = new ServerConnection(this.Client);

            // The node that accepted.
            this.Server = new ServerConnection(netTerminal.PacketTerminal, peerTerminal, connectionId, node, endpoint);
            this.Server.Initialize(new(), this.Embryo);
            this.OppositeClient = new ClientConnection(this.Server);
        }

        public byte[] Embryo { get; } = new byte[Connection.EmbryoSize];

        /// <summary>
        /// Gets the terminal of the node that connected.
        /// </summary>
        public ConnectionTerminal Terminal { get; }

        /// <summary>
        /// Gets the connection that the node received from <see cref="NetTerminal.Connect"/>.
        /// </summary>
        public ClientConnection Client { get; }

        /// <summary>
        /// Gets the connection of the peer that handles the requests of <see cref="Client"/>.
        /// </summary>
        public ServerConnection Server { get; }

        /// <summary>
        /// Gets the connection that <see cref="ClientConnection.PrepareBidirectionalConnection"/> returns: it handles the requests of the peer.
        /// </summary>
        public ServerConnection OppositeServer { get; }

        /// <summary>
        /// Gets the connection that <see cref="ServerConnection.PrepareBidirectionalConnection"/> returns: the peer sends its requests with it.
        /// </summary>
        public ClientConnection OppositeClient { get; }

        public void Dispose()
        {
            this.OppositeClient.Dispose();
            this.Server.Dispose();
            this.OppositeServer.Dispose();
            this.Client.Dispose();
        }
    }
}
