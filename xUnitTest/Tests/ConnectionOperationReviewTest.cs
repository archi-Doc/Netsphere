// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Arc.Crypto;
using Netsphere;
using Netsphere.Core;
using Netsphere.Crypto;
using Netsphere.Misc;
using Netsphere.Responder;
using Xunit;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// Covers the stream helpers and the results that the operations of a connection report.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class ConnectionOperationReviewTest
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(3); // Less than the timeout of an idle transmission.

    private readonly NetFixture fixture;

    public ConnectionOperationReviewTest(NetFixture fixture)
    {
        this.fixture = fixture;
        this.fixture.NetUnit.Services.EnableNetService<IOperationReviewService>();
        OperationReviewService.ReadyToRead = Task.CompletedTask;
        while (OperationReviewService.UploadResults.Reader.TryRead(out _))
        {
        }
    }

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    #region Stream

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(100_000)]
    [InlineData(3_900_000)]
    public async Task StreamHelpersTransferTheWholeContent(int length)
    {
        using var connection = await this.Connect();
        var service = connection.GetService<IOperationReviewService>();
        var data = OperationReviewService.CreateData(length);
        var hash = FarmHash.Hash64(data);

        var upload = await service.Upload(hash, length);
        Assert.NotNull(upload);
        Assert.Equal(NetResult.Success, await NetHelper.StreamToSendStream(new MemoryStream(data), upload, TestToken));
        Assert.InRange(upload.SentLength, length + 1, length + 100); // The hash is sent as a block at the beginning.
        Assert.Equal(0, upload.RemainingLength);

        var uploadAndGetHash = await service.UploadAndGetHash(length);
        Assert.NotNull(uploadAndGetHash);
        var response = await NetHelper.StreamToSendStream(new MemoryStream(data), uploadAndGetHash, TestToken);
        Assert.Equal(NetResult.Success, response.Result);
        Assert.Equal(hash, response.Value);

        var download = await service.Download(length);
        Assert.NotNull(download);
        using var destination = new MemoryStream();
        Assert.Equal(NetResult.Success, await NetHelper.ReceiveStreamToStream(download, destination, TestToken));
        Assert.Equal(data, destination.ToArray());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task FailingSourceCancelsTheUpload(bool withResponse, bool canceled)
    {
        using var connection = await this.Connect();
        var service = connection.GetService<IOperationReviewService>();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var source = new FailingStream(100_000, canceled ? cancellation : null);

        var task = withResponse ? UploadAndGetHash() : Upload();
        if (canceled)
        {
            Assert.Equal(NetResult.Canceled, await task);
        }
        else
        {
            await Assert.ThrowsAsync<IOException>(() => task);
        }

        Assert.Equal(NetResult.Canceled, await ReadUploadResult());

        async Task<NetResult> Upload()
        {
            var stream = await service.Upload(0, 1_000_000);
            Assert.NotNull(stream);
            return await NetHelper.StreamToSendStream(source, stream, cancellation.Token);
        }

        async Task<NetResult> UploadAndGetHash()
        {
            var stream = await service.UploadAndGetHash(1_000_000);
            Assert.NotNull(stream);
            return (await NetHelper.StreamToSendStream(source, stream, cancellation.Token)).Result;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CanceledSendIsReportedToTheServer(bool windowIsFull)
    {
        using var connection = await this.Connect();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        OperationReviewService.ReadyToRead = ready.Task;
        try
        {
            var stream = await connection.GetService<IOperationReviewService>().UploadAndGetHash(NetFixture.MaxStreamLength);
            Assert.NotNull(stream);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
            Assert.Equal(NetResult.Success, await stream.Send(new byte[1_000], cancellation.Token));
            if (windowIsFull)
            {// More than the server buffers while it does not read.
                var pending = stream.Send(new byte[NetFixture.StreamBufferSize * 3], cancellation.Token);
                await Task.Delay(100, TestToken);
                Assert.False(pending.IsCompleted);
                cancellation.Cancel();
                Assert.Equal(NetResult.Canceled, await pending.WaitAsync(WaitLimit, TestToken));
            }
            else
            {
                cancellation.Cancel();
                Assert.Equal(NetResult.Canceled, await stream.Send(new byte[1_000], cancellation.Token));
            }

            ready.SetResult();
            Assert.Equal(NetResult.Canceled, await ReadUploadResult());
            Assert.Equal(NetResult.InvalidOperation, (await stream.CompleteSendAndReceive(TestToken)).Result);
            await WaitUntil(() => connection.SendTransmissionsCount == 0);
        }
        finally
        {
            ready.TrySetResult();
        }
    }

    [Fact]
    public async Task CanceledCompletionIsReportedToTheServer()
    {
        using var connection = await this.Connect();
        var service = connection.GetService<IOperationReviewService>();
        var stream = await service.UploadAndGetHash(1_000_000);
        Assert.NotNull(stream);
        Assert.Equal(NetResult.Success, await stream.Send(new byte[1_000], TestToken));
        Assert.Equal(NetResult.Canceled, (await stream.CompleteSendAndReceive(new(true))).Result);
        Assert.Equal(NetResult.Canceled, await ReadUploadResult());

        // The server is not told about a stream that it does not know.
        stream = await service.UploadAndGetHash(1_000_000);
        Assert.NotNull(stream);
        Assert.Equal(NetResult.Canceled, await stream.Send(new byte[1_000], new(true)));
        Assert.True(stream.SendTransmission.IsDisposed);
        await WaitUntil(() => connection.SendTransmissionsCount == 0);
        Assert.False(OperationReviewService.UploadResults.Reader.TryRead(out _));
    }

    [Fact]
    public async Task ExcessiveDataIsReportedToTheServer()
    {
        using var connection = await this.Connect();
        var stream = await connection.GetService<IOperationReviewService>().UploadAndGetHash(1_000);
        Assert.NotNull(stream);
        Assert.Equal(NetResult.Success, await stream.Send(new byte[999], TestToken));
        Assert.Equal(1, stream.RemainingLength);
        Assert.Equal(NetResult.StreamLengthLimit, await stream.Send(new byte[2], TestToken));
        Assert.Equal(NetResult.Canceled, await ReadUploadResult());
    }

    [Theory]
    [InlineData(10)]
    [InlineData(1_500_000)] // The server fails while the client does not read, and the window is full.
    public async Task IncompleteDownloadIsCanceled(int length)
    {
        using var connection = await this.Connect();
        var stream = await connection.GetService<IOperationReviewService>().DownloadAndFail(length);
        Assert.NotNull(stream);
        await Task.Delay(100, TestToken);

        using var destination = new MemoryStream();
        Assert.Equal(NetResult.Canceled, await NetHelper.ReceiveStreamToStream(stream, destination, TestToken).WaitAsync(WaitLimit, TestToken));
        Assert.Equal(OperationReviewService.CreateData(length), destination.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailingDestinationReleasesTheDownload(bool canceled)
    {
        using var connection = await this.Connect();
        var stream = await connection.GetService<IOperationReviewService>().Download(1_500_000); // Longer than the window.
        Assert.NotNull(stream);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var task = NetHelper.ReceiveStreamToStream(stream, new FailingDestination(canceled ? cancellation : null), cancellation.Token);
        if (canceled)
        {
            Assert.Equal(NetResult.Canceled, await task);
        }
        else
        {
            await Assert.ThrowsAsync<IOException>(() => task);
        }

        Assert.True(stream.ReceiveTransmission.IsDisposed);
        Assert.NotEqual(NetResult.Success, (await stream.Receive(new byte[1], TestToken)).Result);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1_000)]
    [InlineData(3_000_000)]
    public async Task TestStreamResponderReturnsTheRequestedLength(int length)
    {
        this.fixture.NetUnit.Responders.Register(TestStreamResponder.Instance);
        using var connection = await this.Connect();
        var (result, stream) = await connection.SendAndReceiveStream(length, TestStreamResponder.Instance.DataId, TestToken);
        Assert.Equal(NetResult.Success, result);
        Assert.NotNull(stream);
        Assert.Equal(length, stream.MaxStreamLength);

        using var destination = new MemoryStream();
        Assert.Equal(NetResult.Success, await NetHelper.ReceiveStreamToStream(stream, destination, TestToken));
        Assert.Equal(length, destination.Length);
        Assert.Equal(stream.DataId, FarmHash.Hash64(destination.ToArray()));
    }

    [Fact]
    public async Task TestStreamResponderReportsErrors()
    {
        this.fixture.NetUnit.Responders.Register(TestStreamResponder.Instance);
        using var connection = await this.Connect();
        Assert.Equal((NetResult.StreamLengthLimit, null), await connection.SendAndReceiveStream((int)NetFixture.MaxStreamLength + 1, TestStreamResponder.Instance.DataId, TestToken));
        Assert.Equal((NetResult.DeserializationFailed, null), await connection.SendAndReceiveStream("text", TestStreamResponder.Instance.DataId, TestToken));
    }

    [Fact]
    public async Task ServerReusesTheSendStreamOfTheRequest()
    {
        using var client = await this.Connect();
        var server = new ServerConnection(client);
        var context = new TransmissionContext(server, 1, 0, 0, default);
        Assert.Throws<InvalidOperationException>(() => context.GetReceiveStream());
        Assert.Equal((NetResult.StreamLengthLimit, null), context.GetSendStream(NetFixture.MaxStreamLength + 1));
        Assert.Equal((NetResult.StreamLengthLimit, null), context.GetSendStream(-1));

        var (result, stream) = context.GetSendStream(1_000, 1);
        Assert.Equal(NetResult.Success, result);
        Assert.NotNull(stream);
        Assert.Equal((NetResult.Success, stream), context.GetSendStream(1_000));
        Assert.Equal((NetResult.InvalidOperation, null), context.GetSendStream(1_001));
        Assert.Equal(NetResult.InvalidOperation, context.SendAndForget(1));
        Assert.Equal((NetResult.NoTransmission, null), new TransmissionContext(server, 1, 0, 0, default).GetSendStream(1)); // The identifier is in use.
        Assert.Equal(NetResult.NoTransmission, new TransmissionContext(server, 1, 0, 0, default).SendAndForget(1));
        stream.Dispose(true);

        context = new(server, 2, 0, 0, default);
        Assert.Equal(NetResult.SerializationFailed, context.SendAndForget(this));
        Assert.Equal(NetResult.Success, context.SendAndForget(1));
        Assert.Equal((NetResult.InvalidOperation, null), context.GetSendStream(1));

        server.ChangeStateInternal(Connection.State.Closed);
        Assert.Equal((NetResult.Closed, null), new TransmissionContext(server, 3, 0, 0, default).GetSendStream(1));
        Assert.Equal(NetResult.Closed, new TransmissionContext(server, 3, 0, 0, default).SendAndForget(1));
        server.CloseAllTransmission();
    }

    #endregion

    #region Agreement

    [Fact]
    public async Task StreamServiceUpdatesTheAgreement()
    {
        const int Length = 5_000_000; // Exceeds the default agreement.

        var terminal = this.fixture.NetUnit.NetTerminal;
        var node = Alternative.NetNode.ToString();
        using var seedKey = SeedKey.NewSignature();
        var key = seedKey.UnsafeToString();

        // The helper reuses a connection, and an open one is preferred. Without it, a connection that another test closed a moment ago would be opened again:
        // the server side of such a connection may have been created while the service was disabled, or its agreement may have been extended.
        using var open = await this.Connect();
        var (connection, service) = await NetHelper.TryGetStreamService<IOperationReviewService>(terminal, node, key, Length);
        Assert.NotNull(connection);
        Assert.NotNull(service);
        try
        {
            Assert.Equal(Length, connection.Agreement.MaxStreamLength);
            var data = OperationReviewService.CreateData(Length);
            var stream = await service.UploadAndGetHash(Length);
            Assert.NotNull(stream);
            Assert.Equal(FarmHash.Hash64(data), (await NetHelper.StreamToSendStream(new MemoryStream(data), stream, TestToken)).Value);
        }
        finally
        {
            connection.Close();
        }

        Assert.Equal(default, await NetHelper.TryGetStreamService<IOperationReviewService>(terminal, node, key, OperationReviewService.MaxStreamLength + 1)); // Refused
        Assert.Equal(default, await NetHelper.TryGetStreamService<IOperationReviewService>(terminal, node, "invalid", Length));
        Assert.Equal(default, await NetHelper.TryGetStreamService<IOperationReviewService>(terminal, "invalid", key, Length));

        (connection, service) = await NetHelper.TryGetStreamService<IOperationReviewService>(terminal, Alternative.Name, key, Length);
        Assert.NotNull(connection);
        Assert.NotNull(service);
        connection.Close();
    }

    [Fact]
    public async Task NodeIsFoundFromTheAddress()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        Assert.Equal(Alternative.NetNode, await NetHelper.TryGetNetNode(terminal, Alternative.NetNode.ToString()));
        Assert.Equal(Alternative.NetNode, await NetHelper.TryGetNetNode(terminal, Alternative.NetAddress.ToString()));
        Assert.Null(await NetHelper.TryGetNetNode(terminal, "invalid"));

        using var connection = await terminal.UnsafeConnect(Alternative.NetAddress, Connection.ConnectMode.NoReuse); // A connection that another test has just closed may lack the service.
        Assert.NotNull(connection);
        Assert.Equal(3, (await connection.GetService<IOperationReviewService>().Add(1, 2)).Value);
    }

    #endregion

    #region Service

    [Fact]
    public async Task ServicesAreEnabledForEachConnection()
    {
        using var client = await this.Connect();
        var context = new ServerConnection(client).GetContext();
        Assert.False(context.IsNetServiceEnabled<IBasicService>()); // The client side of a bidirectional connection provides no services by default.
        Assert.False(context.IsNetServiceEnabled<IOperationReviewService>());
        Assert.Null(context.GetOrCreateNetService<IOperationReviewService>());
        Assert.True(context.EnableNetService<IBasicService>());
        Assert.True(context.EnableNetService<IOperationReviewService>());
        Assert.True(context.EnableNetService<IFilterTestService>());
        Assert.True(context.IsNetServiceEnabled<IOperationReviewService>());

        var service = context.GetOrCreateNetService<IOperationReviewService>();
        Assert.IsType<OperationReviewService>(service);
        Assert.Same(service, context.GetOrCreateNetService<IOperationReviewService>());

        var closed = OperationReviewService.ClosedConnections;
        Assert.True(context.DisableNetService<IOperationReviewService>());
        Assert.Equal(closed + 1, OperationReviewService.ClosedConnections);
        Assert.False(context.DisableNetService<IOperationReviewService>());
        Assert.False(context.IsNetServiceEnabled<IOperationReviewService>());
        Assert.Null(context.GetOrCreateNetService<IOperationReviewService>());
        Assert.True(context.IsNetServiceEnabled<IBasicService>());
        Assert.True(context.IsNetServiceEnabled<IFilterTestService>());

        Assert.True(context.EnableNetService<IOperationReviewService>());
        Assert.True(context.EnableNetService<IOperationReviewService>());
        Assert.NotSame(service, context.GetOrCreateNetService<IOperationReviewService>());
        Assert.False(context.EnableNetService<IDisposable>());
    }

    [Fact]
    public async Task DisabledServiceIsNotAvailableToNewConnections()
    {
        var services = this.fixture.NetUnit.NetTerminal.Services;
        using var connected = await this.Connect();
        Assert.Equal(3, (await connected.GetService<IOperationReviewService>().Add(1, 2)).Value);
        Assert.True(services.DisableService<IOperationReviewService>());
        Assert.False(services.DisableService<IOperationReviewService>());
        try
        {
            using var connection = await this.Connect();
            var service = connection.GetService<IOperationReviewService>();
            Assert.Equal(NetResult.NoNetService, (await service.Add(1, 2)).Result);
            var stream = await service.UploadAndGetHash(1_000);
            Assert.NotNull(stream);
            Assert.Equal(NetResult.NoNetService, (await stream.CompleteSendAndReceive(TestToken)).Result);

            Assert.Equal(3, (await connected.GetService<IOperationReviewService>().Add(1, 2)).Value);
        }
        finally
        {
            services.EnableNetService<IOperationReviewService>();
        }

        Assert.Throws<InvalidOperationException>(() => services.EnableNetService<INetServiceWithUpdateAgreement>());
    }

    #endregion

    #region ClientConnection

    [Fact]
    public async Task ClosedConnectionReportsTheSameResult()
    {
        using var connection = await this.Connect();
        using var other = await this.Connect();
        var service = connection.GetService<IOperationReviewService>();
        using var seedKey = SeedKey.NewSignature();
        var token = AuthenticationToken.CreateAndSign(seedKey, connection);
        connection.CloseInternal();
        Assert.True(connection.IsClosed);
        Assert.False(connection.IsActive);

        Assert.Equal(NetResult.Closed, await connection.Send(1, 0, TestToken));
        Assert.Equal(NetResult.Closed, (await connection.SendAndReceive<int, int>(1, 0, TestToken)).Result);
        Assert.Equal((NetResult.Closed, null), await connection.SendAndReceiveStream(1, 0, TestToken));
        Assert.Equal((NetResult.Closed, null), connection.SendStream(1));
        Assert.Equal((NetResult.Closed, null), connection.SendStreamAndReceive<int>(1));
        Assert.Equal((NetResult.Closed, null), await connection.SendBlockAndStream(1, 1));
        Assert.Equal((NetResult.Closed, null), await connection.SendBlockAndStreamAndReceive<int, int>(1, 1));
        Assert.Equal(NetResult.Closed, await connection.SetAuthenticationToken(token));

        Assert.Equal(NetResult.Closed, (await service.Add(1, 2)).Result);
        Assert.Null(await service.Download(1));
        Assert.Null(await service.Upload(0, 1));
        Assert.Null(await service.UploadAndGetHash(1));
        Assert.Equal(NetResult.Closed, await service.UpdateAgreement(new(connection.Agreement)));
        var result = NetResult.Success;
        var channel = new ResponseChannel<int>((x, _) => result = x);
        service.AddToChannel(1, 2, ref channel);
        Assert.Equal(NetResult.Closed, result);

        Assert.True(other.IsActive); // Another connection to the same node
        Assert.Equal(3, (await other.GetService<IOperationReviewService>().Add(1, 2)).Value);
    }

    [Fact]
    public async Task ClosingAConnectionEndsTheWaitForATransmission()
    {
        using var connection = await this.Connect();
        var transmissions = new List<SendTransmission>();
        while (connection.TryCreateSendTransmission() is { } transmission)
        {
            transmissions.Add(transmission);
        }

        Assert.Equal((NetResult.NoTransmission, null), connection.SendStream(1));
        var channelResult = NetResult.Success;
        var channel = new ResponseChannel<int>((x, _) => channelResult = x);
        connection.GetService<IOperationReviewService>().AddToChannel(1, 2, ref channel);
        Assert.Equal(NetResult.NoTransmission, channelResult);

        var send = connection.Send(1, 0, TestToken);
        var sendAndReceive = connection.SendAndReceive<int, int>(1, 0, TestToken);
        var receiveStream = connection.SendAndReceiveStream(1, 0, TestToken);
        var add = connection.GetService<IOperationReviewService>().Add(1, 2);
        Assert.False(send.IsCompleted || sendAndReceive.IsCompleted || receiveStream.IsCompleted || add.IsCompleted);

        connection.CloseInternal();
        Assert.Equal(NetResult.Closed, await send.WaitAsync(WaitLimit, TestToken));
        Assert.Equal(NetResult.Closed, (await sendAndReceive.WaitAsync(WaitLimit, TestToken)).Result);
        Assert.Equal(NetResult.Closed, (await receiveStream.WaitAsync(WaitLimit, TestToken)).Result);
        Assert.Equal(NetResult.Closed, (await add.WaitAsync(WaitLimit, TestToken)).Result);
    }

    [Fact]
    public async Task InvalidRequestsAreRejectedBeforeSending()
    {
        using var connection = await this.Connect();
        var large = new byte[NetFixture.MaxBlockSize + 1];
        Assert.Equal(NetResult.SerializationFailed, await connection.Send(this, 0, TestToken));
        Assert.Equal(NetResult.SerializationFailed, (await connection.SendAndReceive<ConnectionOperationReviewTest, int>(this, 1, TestToken)).Result);
        Assert.Equal((NetResult.SerializationFailed, null), await connection.SendAndReceiveStream(this, 0, TestToken));
        Assert.Equal((NetResult.SerializationFailed, null), await connection.SendBlockAndStream(this, 1));
        Assert.Equal((NetResult.SerializationFailed, null), await connection.SendBlockAndStreamAndReceive<ConnectionOperationReviewTest, int>(this, 1));
        Assert.Equal(NetResult.BlockSizeLimit, await connection.Send(large, 0, TestToken));
        Assert.Equal(NetResult.BlockSizeLimit, (await connection.SendAndReceive<byte[], int>(large, 0, TestToken)).Result);
        Assert.Equal((NetResult.BlockSizeLimit, null), await connection.SendAndReceiveStream(large, 0, TestToken));
        Assert.Equal((NetResult.BlockSizeLimit, null), await connection.SendBlockAndStream(large, 1));
        Assert.Equal((NetResult.BlockSizeLimit, null), await connection.SendBlockAndStreamAndReceive<byte[], int>(large, 1));
        foreach (var length in new long[] { -1, NetFixture.MaxStreamLength + 1, long.MaxValue })
        {
            Assert.Equal((NetResult.StreamLengthLimit, null), connection.SendStream(length));
            Assert.Equal((NetResult.StreamLengthLimit, null), connection.SendStreamAndReceive<int>(length));
            Assert.Equal((NetResult.StreamLengthLimit, null), await connection.SendBlockAndStream(1, length));
            Assert.Equal((NetResult.StreamLengthLimit, null), await connection.SendBlockAndStreamAndReceive<int, int>(1, length));
        }

        Assert.Equal(0, connection.SendTransmissionsCount);
        Assert.Equal(0, connection.ReceiveTransmissionsCount);
        Assert.True(connection.IsActive);
        Assert.Equal(3, (await connection.GetService<IOperationReviewService>().Add(1, 2)).Value);
    }

    [Fact]
    public async Task ReceiveCompletionIsAwaited()
    {
        using var connection = await this.Connect();
        await connection.WaitForReceiveCompletion(TestToken); // Nothing to wait for
        using var transmission = connection.TryCreateReceiveTransmission(1, null);
        Assert.NotNull(transmission);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        var canceled = connection.WaitForReceiveCompletion(cancellation.Token);
        var completed = connection.WaitForReceiveCompletion(TestToken);
        cancellation.Cancel();
        await canceled.WaitAsync(WaitLimit, TestToken);
        Assert.False(completed.IsCompleted);
        transmission.Dispose();
        await completed.WaitAsync(WaitLimit, TestToken);

        var sum = 0;
        var service = connection.GetService<IOperationReviewService>();
        for (var i = 0; i < 4; i++)
        {
            var channel = new ResponseChannel<int>((_, x) => Interlocked.Add(ref sum, x));
            service.AddToChannel(i, 1, ref channel);
        }

        await connection.WaitForReceiveCompletion(TestToken);
        await WaitUntil(() => Volatile.Read(ref sum) == 10);
    }

    [Fact]
    public async Task ConnectionsAreOrderedByTheirIdentifiers()
    {
        using var first = await this.Connect();
        using var second = await this.Connect();
        Assert.True(first.Equals(first));
        Assert.False(first.Equals(second));
        Assert.False(first.Equals(null));
        Assert.Equal(1, first.CompareTo(null));
        Assert.Equal(0, first.CompareTo(first));
        Assert.Equal(-first.CompareTo(second), second.CompareTo(first));
        Assert.NotEqual(0, first.CompareTo(second));
        Assert.NotEmpty(first.ToString());

        var server1 = new ServerConnection(first);
        var server2 = new ServerConnection(second);
        Assert.True(server1.Equals(new ServerConnection(first)));
        Assert.False(server1.Equals(server2));
        Assert.False(server1.Equals(null));
        Assert.Equal(1, server1.CompareTo(null));
        Assert.Equal(0, server1.CompareTo(server1));
        Assert.Equal(first.CompareTo(second), server1.CompareTo(server2));
        Assert.Equal(-server1.CompareTo(server2), server2.CompareTo(server1));
        Assert.Equal(first.GetHashCode(), server1.GetHashCode());
        Assert.Same(server1.GetContext(), server1.GetContext<ServerConnectionContext>());
        Assert.Same(first.GetContext(), first.GetContext<ClientConnectionContext>());
    }

    #endregion

    private static async Task<NetResult> ReadUploadResult()
        => await OperationReviewService.UploadResults.Reader.ReadAsync(TestToken).AsTask().WaitAsync(WaitLimit, TestToken);

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++)
        {
            await Task.Delay(10, TestToken);
        }

        Assert.True(condition());
    }

    private async Task<ClientConnection> Connect()
    {
        var connection = await this.fixture.NetUnit.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse, 0);
        Assert.NotNull(connection);
        return connection;
    }

    private sealed class FailingDestination(CancellationTokenSource? cancellation) : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellation?.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException("Destination failure");
        }
    }

    private sealed class FailingStream(int length, CancellationTokenSource? cancellation) : MemoryStream(new byte[length])
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, CancellationToken.None);
            if (read > 0)
            {
                return read;
            }

            if (cancellation is null)
            {
                throw new IOException("Source failure");
            }

            cancellation.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return 0;
        }
    }
}
