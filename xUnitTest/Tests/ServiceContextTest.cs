// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere;
using Netsphere.Core;
using Netsphere.Crypto;
using Netsphere.Responder;
using Xunit;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// What a service learns from its context, and what a client receives when a service or a responder cannot answer.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class ServiceContextTest
{
    private readonly NetFixture fixture;

    public ServiceContextTest(NetFixture fixture)
    {
        this.fixture = fixture;
        this.fixture.NetUnit.Services.EnableNetService<IServiceContextTestService>();
        this.fixture.NetUnit.Services.EnableNetService<IUncreatableTestService>();
        this.fixture.NetUnit.Responders.Register(TestStreamResponder.Instance);
        this.fixture.NetUnit.Responders.Register(OversizedAsyncResponder.Instance);
        this.fixture.NetUnit.Responders.Register(EmptyAsyncResponder.Instance);
    }

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AServiceSeesTheAuthenticationOfTheClient()
    {
        using var connection = await this.Connect();
        var service = connection.GetService<IServiceContextTestService>();
        var seedKey = SeedKey.NewSignature();
        var publicKey = seedKey.GetSignaturePublicKey();
        var otherKey = SeedKey.NewSignature().GetSignaturePublicKey();
        Assert.False(await service.IsAuthenticated());
        Assert.False(await service.IsAuthenticatedWith(publicKey));

        var token = AuthenticationToken.CreateAndSign(seedKey, connection);
        Assert.Equal(NetResult.Success, await connection.SetAuthenticationToken(token));
        Assert.True(await service.IsAuthenticated());
        Assert.True(await service.IsAuthenticatedWith(publicKey));
        Assert.False(await service.IsAuthenticatedWith(otherKey));

        // The client remembers the token that the server has accepted, so the second call sends nothing.
        var sent = connection.SendCount;
        Assert.Equal(NetResult.Success, await connection.SetAuthenticationToken(token));
        Assert.Equal(sent, connection.SendCount);
        Assert.True(connection.GetContext().AuthenticationTokenEquals(publicKey));
        Assert.False(connection.GetContext().AuthenticationTokenEquals(otherKey));
    }

    [Fact]
    public async Task AServiceRespondsToAStreamAfterItsEnd()
    {
        using var connection = await this.Connect();
        var stream = await connection.GetService<IServiceContextTestService>().RespondTooEarly(5_000);
        Assert.NotNull(stream);
        Assert.Equal(NetResult.Success, await stream.Send(new byte[3_000], CancellationToken));
        var response = await stream.CompleteSendAndReceive(CancellationToken);
        Assert.Equal(NetResult.Success, response.Result);
        Assert.Equal(5_000, response.Value);
    }

    [Fact]
    public async Task ACanceledReadEndsTheStream()
    {
        using var connection = await this.Connect();
        var (result, stream) = await connection.SendAndReceiveStream(200_000, TestStreamResponder.Instance.DataId, CancellationToken);
        Assert.Equal(NetResult.Success, result);
        Assert.NotNull(stream);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var buffer = new byte[1_000];
        Assert.Equal(NetResult.Canceled, (await stream.Receive(buffer, cancellation.Token)).Result);
        Assert.Equal(NetResult.Canceled, (await stream.Receive(buffer, CancellationToken)).Result); // The data that has arrived is not available anymore.
        Assert.True(connection.IsOpen);
    }

    [Fact]
    public async Task ARequestThatCannotBeAnsweredReportsTheReason()
    {
        using var connection = await this.Connect();

        // The service provider throws an exception, because nothing provides the argument of the constructor.
        Assert.Equal(NetResult.UnknownError, (await connection.GetService<IUncreatableTestService>().Get()).Result);

        // The responder answers with more than a block may contain.
        Assert.Equal(NetResult.BlockSizeLimit, (await connection.SendAndReceive<DateTime, byte[]>(default, 0, CancellationToken)).Result);

        // The responder does not override its method, which returns no value.
        var empty = await connection.SendAndReceive<TimeSpan, string>(default, 0, CancellationToken);
        Assert.Equal(NetResult.Success, empty.Result);
        Assert.Null(empty.Value);

        // The stream would be longer than the agreement allows.
        var (result, stream) = await connection.SendAndReceiveStream((int)NetFixture.MaxStreamLength + 1, TestStreamResponder.Instance.DataId, CancellationToken);
        Assert.Equal(NetResult.StreamLengthLimit, result);
        Assert.Null(stream);
        Assert.True(connection.IsOpen);
    }

    private async Task<ClientConnection> Connect()
    {
        var connection = await this.fixture.NetUnit.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);
        return connection;
    }

    private sealed class OversizedAsyncResponder : AsyncResponder<DateTime, byte[]>
    {
        public static readonly OversizedAsyncResponder Instance = new();

        public override NetResultAndValue<byte[]> RespondAsync(DateTime value)
            => new(new byte[NetFixture.MaxBlockSize + 1]);
    }

    private sealed class EmptyAsyncResponder : AsyncResponder<TimeSpan, string>
    {
        public static readonly EmptyAsyncResponder Instance = new();
    }
}
