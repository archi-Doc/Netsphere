// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Net;
using Arc.Collections;
using Arc.Unit;
using Microsoft.Extensions.DependencyInjection;
using Netsphere;
using Netsphere.Core;
using Netsphere.Internal;
using Netsphere.Misc;
using Netsphere.Relay;
using Netsphere.Responder;
using Netsphere.Stats;
using Xunit;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// Requests that cannot be sent, are not answered, are canceled, or are malformed: the caller gets the reason, and nothing is left behind.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class RequestFailureReviewTest
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);

    private readonly NetFixture fixture;

    public RequestFailureReviewTest(NetFixture fixture) => this.fixture = fixture;

    public enum Request
    {
        Send,
        SendAndReceive,
        SendAndReceiveStream,
        Rpc,
        RpcStream,
    }

    public static TheoryData<Request> Requests => new(Enum.GetValues<Request>());

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Theory]
    [MemberData(nameof(Requests))]
    public async Task ARequestThatIsTooLargeIsNotSent(Request request)
    {
        using var connection = this.CreateConnection(new() { MaxBlockSize = 100, });
        Assert.Equal(NetResult.BlockSizeLimit, await Call(connection, request, 1_000, TestToken).WaitAsync(WaitLimit, TestToken));
        AssertReleased(connection);
    }

    [Theory]
    [MemberData(nameof(Requests))]
    public async Task ARequestWithoutAnAnswerTimesOut(Request request)
    {
        using var connection = this.CreateConnection(new() { TransmissionTimeout = TimeSpan.FromMilliseconds(50), });
        Assert.Equal(NetResult.Timeout, await Call(connection, request, 10, TestToken).WaitAsync(WaitLimit, TestToken));
        AssertReleased(connection);
    }

    [Theory]
    [MemberData(nameof(Requests))]
    public async Task ACanceledRequestStopsWaiting(Request request)
    {
        using var connection = this.CreateConnection(new() { TransmissionTimeout = TimeSpan.FromSeconds(30), });
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var pending = Call(connection, request, 10, cancellation.Token);
        Assert.False(pending.IsCompleted);
        cancellation.Cancel();
        Assert.Equal(NetResult.Canceled, await pending.WaitAsync(WaitLimit, TestToken));
        AssertReleased(connection);
    }

    [Theory]
    [MemberData(nameof(Requests))]
    public async Task ARequestWaitsForATransmissionAndThenGivesUp(Request request)
    {
        using var connection = this.CreateConnection(new() { MaxTransmissions = 1, TransmissionTimeout = TimeSpan.FromMilliseconds(50), });
        using var occupied = connection.TryCreateSendTransmission();
        Assert.NotNull(occupied);
        Assert.Equal(NetResult.NoTransmission, await Call(connection, request, 10, TestToken).WaitAsync(WaitLimit, TestToken));
        Assert.Equal(1, connection.SendTransmissionsCount);
        Assert.Equal(0, connection.ReceiveTransmissionsCount);
    }

    [Theory]
    [MemberData(nameof(Requests))]
    public async Task ARequestOfAClosedConnectionIsRejected(Request request)
    {
        using var connection = this.CreateConnection(new());
        connection.ChangeStateInternal(Connection.State.Closed);
        Assert.Equal(NetResult.Closed, await Call(connection, request, 10, TestToken).WaitAsync(WaitLimit, TestToken));
        AssertReleased(connection);
    }

    [Theory]
    [MemberData(nameof(Requests))]
    public async Task ARequestThatWaitsForATransmissionEndsWithTheClosing(Request request)
    {
        for (var i = 0; i < 50; i++)
        {
            using var connection = this.CreateConnection(new() { MaxTransmissions = 1, TransmissionTimeout = TimeSpan.FromSeconds(30), });
            using var occupied = connection.TryCreateSendTransmission();
            Assert.NotNull(occupied);
            var pending = Call(connection, request, 10, TestToken);
            Assert.False(pending.IsCompleted);

            // The connection is closed and opened again at once, usually before the request continues. The request has ended nevertheless, and not because the transmission was in use.
            connection.ChangeStateInternal(Connection.State.Closed);
            connection.CloseTransmissions();
            connection.ChangeStateInternal(Connection.State.Open);
            Assert.Equal(NetResult.Closed, await pending.WaitAsync(WaitLimit, TestToken));
            AssertReleased(connection);
        }
    }

    [Fact]
    public async Task ACallbackReceivesTheReasonOfAFailedRequest()
    {
        // Too large.
        using var limited = this.CreateConnection(new() { MaxBlockSize = 100, });
        Assert.Equal(NetResult.BlockSizeLimit, await CallBack(limited, 1_000));
        AssertReleased(limited);

        // All transmissions are in use. A callback request does not wait for one.
        using var busy = this.CreateConnection(new() { MaxTransmissions = 1, });
        using var occupied = busy.TryCreateSendTransmission();
        Assert.NotNull(occupied);
        Assert.Equal(NetResult.NoTransmission, await CallBack(busy, 10));

        // Closed while the request is pending.
        using var closing = this.CreateConnection(new());
        var channel = new Channel();
        Send(closing, 10, channel);
        Assert.False(channel.Result.IsCompleted);
        closing.CloseTransmissions();
        Assert.Equal(NetResult.Closed, await channel.Result.WaitAsync(WaitLimit, TestToken));

        async Task<NetResult> CallBack(ClientConnection connection, int length)
        {
            var channel = new Channel();
            Send(connection, length, channel);
            return await channel.Result.WaitAsync(WaitLimit, TestToken);
        }

        static void Send(ClientConnection connection, int length, Channel channel)
        {
            var memory = BytePool.Default.Rent(length).AsMemory(0, length);
            ((IClientConnectionInternal)connection).RpcSendAndReceive2(memory, 1, channel);
            memory.Return();
        }
    }

    [Fact]
    public async Task AStreamRequestThatIsAnsweredWithABlockIsInvalid()
    {// The responder sends a block instead of a stream.
        this.fixture.NetUnit.Responders.Register(MemoryResponder.Instance);
        using var connection = await this.fixture.NetUnit.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);
        var result = await connection.SendAndReceiveStream<Memory<byte>>(new byte[10], MemoryResponder.Instance.DataId, TestToken);
        Assert.Equal(NetResult.InvalidData, result.Result);
        Assert.Null(result.Stream);
        Assert.Equal(0, connection.ReceiveTransmissionsCount);
    }

    [Fact]
    public async Task ASourceThatExceedsTheStreamEndsTheUpload()
    {
        using var connection = await this.fixture.NetUnit.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);
        var service = connection.GetService<IStreamService>();
        var hash = await service.PutAndGetHash(1_000);
        Assert.NotNull(hash);
        Assert.Equal(NetResult.StreamLengthLimit, (await NetHelper.StreamToSendStream(new MemoryStream(new byte[2_000]), hash, TestToken)).Result);

        // The connection and the service are still usable.
        Assert.Equal(2, await connection.GetService<IBasicService>().IncrementInt(1));
    }

    [Fact]
    public async Task AFailedSourceCancelsTheUploadWithAResponse()
    {
        using var connection = await this.fixture.NetUnit.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);
        var upload = await connection.GetService<IStreamService>().PutAndGetHash(1_000);
        Assert.NotNull(upload);
        await Assert.ThrowsAsync<IOException>(() => NetHelper.StreamToSendStream(new FailingStream(), upload, TestToken));
        Assert.Equal(2, await connection.GetService<IBasicService>().IncrementInt(1));
    }

    [Fact]
    public async Task ABlockThatTheResponderCannotReadIsReported()
    {
        this.fixture.NetUnit.Responders.Register(TestBlockResponder.Instance);
        using var connection = await this.fixture.NetUnit.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);

        var block = TestBlock.Create(2_000);
        var echo = await connection.SendAndReceive<TestBlock, TestBlock>(block, cancellationToken: TestToken);
        Assert.Equal(NetResult.Success, echo.Result);
        Assert.Equal(block, echo.Value);

        var invalid = await connection.SendAndReceive<string, TestBlock>("This is not a test block.", TestBlockResponder.Instance.DataId, TestToken);
        Assert.Equal(NetResult.DeserializationFailed, invalid.Result);
    }

    [Fact]
    public void RelaysAreNotAcceptedWithoutARelayControl()
    {
        var control = NoRelayControl.Instance;
        Assert.Equal(0, control.MaxRelayExchanges);
        Assert.Equal(0, control.DefaultRelayRetensionMics);
        Assert.Equal(0, control.DefaultMaxRelayPoint);
        Assert.Equal(0, control.DefaultRestrictedIntervalMics);

        // An agent without a place for an exchange rejects every relay.
        var agent = new RelayAgent(control, this.fixture.NetUnit.NetTerminal);
        using var client = this.CreateConnection(new());
        using var server = new ServerConnection(client);
        Assert.Equal(RelayResult.RelayExchangeLimit, agent.AddExchange(server, new AssignRelayBlock(false, false), out var inner, out var outer));
        Assert.Equal((0, 0), (inner, outer));
        Assert.Equal(0, agent.NumberOfExchanges);
    }

    [Fact]
    public void TheResultOfAConnectionAndItsServiceIsConsistent()
    {
        using var connection = this.CreateConnection(new());
        var service = connection.GetService<IBasicService>();
        var success = new ConnectionAndService<IBasicService>(connection, service);
        Assert.True(success.IsSuccess);
        Assert.False(success.IsFailure);
        Assert.Same(connection, success.Connection);

        var failure = new ConnectionAndService<IBasicService>(NetResult.NoNetwork);
        Assert.False(failure.IsSuccess);
        Assert.True(failure.IsFailure);
        Assert.Equal(NetResult.NoNetwork, failure.Result);
        failure.Dispose(); // Without a connection, there is nothing to release.

        // A success without a connection is not one.
        Assert.True(new ConnectionAndService<IBasicService>(NetResult.Success).IsFailure);
    }

    private static async Task<NetResult> Call(ClientConnection connection, Request request, int length, CancellationToken cancellationToken)
    {
        var data = new byte[length];
        if (request == Request.Send)
        {
            return await connection.Send(data, 1, cancellationToken);
        }
        else if (request == Request.SendAndReceive)
        {
            return (await connection.SendAndReceive<byte[], int>(data, 1, cancellationToken)).Result;
        }
        else if (request == Request.SendAndReceiveStream)
        {
            var response = await connection.SendAndReceiveStream(data, 1, cancellationToken);
            Assert.Null(response.Stream);
            return response.Result;
        }

        var memory = BytePool.Default.Rent(length).AsMemory(0, length);
        var owner = memory.Owner!;
        try
        {
            if (request == Request.Rpc)
            {
                return (await ((IClientConnectionInternal)connection).RpcSendAndReceive(memory, 1, cancellationToken)).Result;
            }
            else
            {
                var response = await ((IClientConnectionInternal)connection).RpcSendAndReceiveStream(memory, 1, cancellationToken);
                Assert.Null(response.Stream);
                return response.Result;
            }
        }
        finally
        {
            Assert.Equal(1, owner.ReferenceCount); // The caller still owns the request.
            memory.Return();
        }
    }

    private static void AssertReleased(ClientConnection connection)
    {
        Assert.Equal(0, connection.SendTransmissionsCount);
        Assert.Equal(0, connection.ReceiveTransmissionsCount);
        Assert.Equal(0, connection.GetCongestionControl().NumberInFlight);
    }

    private ClientConnection CreateConnection(ConnectionAgreement agreement)
    {// Nothing sends the genes of this terminal, so nothing answers.
        var terminal = this.fixture.NetUnit.NetTerminal;
        var connections = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, terminal);
        var packets = new Netsphere.Packet.PacketTerminal(this.fixture.NetUnit.NetBase, terminal, this.fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>().RootLogService.GetLogger<Netsphere.Packet.PacketTerminal>());
        var connection = new ClientConnection(packets, connections, 12345, Alternative.NetNode, new(0, new IPEndPoint(IPAddress.Loopback, 12345)));
        connection.Initialize(agreement, new byte[Connection.EmbryoSize]);
        return connection;
    }

    private sealed class Channel : IResponseChannelInternal
    {
        private readonly TaskCompletionSource<NetResult> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<NetResult> Result => this.completion.Task;

        public void Invoke(NetResult result) => this.completion.SetResult(result);

        public void Invoke(NetResponse response) => this.completion.SetResult(response.Result); // The caller owns the memory.
    }

    private sealed class FailingStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => throw new IOException("The source failed.");
    }
}
