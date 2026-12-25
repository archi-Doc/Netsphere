// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Net;
using System.Reflection;
using Arc.Collections;
using Arc.Crypto;
using Netsphere;
using Netsphere.Core;
using Netsphere.Crypto;
using Netsphere.Internal;
using Netsphere.Packet;
using Netsphere.Responder;
using Xunit;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// Covers how long pending requests are retained, and how promptly waiting operations resume.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class PendingRequestReviewTest
{
    private const int Handoffs = 20;

    // Polling every 100 ms would need at least 2 seconds for all handoffs.
    private static readonly TimeSpan HandoffLimit = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);

    private readonly NetFixture fixture;

    public PendingRequestReviewTest(NetFixture fixture) => this.fixture = fixture;

    [Fact]
    public async Task CleaningHonorsTheAgreedTransmissionTimeout()
    {
        using var connection = this.CreateConnection(new() { TransmissionTimeout = TimeSpan.FromSeconds(30) });
        var completion = new TaskCompletionSource<NetResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var slow = connection.TryCreateReceiveTransmission(1, completion);
        Assert.NotNull(slow);
        slow.ReceivedOrDisposedMics = Mics.FastSystem - NetConstants.TransmissionTimeoutMics - 1;

        // Starting another request releases expired receivers, but this one may still receive its response.
        using var next = connection.TryCreateReceiveTransmission(2, null);
        Assert.NotNull(next);
        Assert.False(slow.IsDisposed);
        Assert.False(completion.Task.IsCompleted);

        slow.ReceivedOrDisposedMics = Mics.FastSystem - Mics.FromSeconds(40);
        connection.CleanTransmission();
        Assert.True(slow.IsDisposed);
        Assert.False(next.IsDisposed);
        Assert.Equal(NetResult.Timeout, (await completion.Task.WaitAsync(WaitLimit, TestContext.Current.CancellationToken)).Result);
    }

    [Fact]
    public void SendCleaningHonorsTheAgreedTransmissionTimeout()
    {
        using var connection = this.CreateConnection(new() { TransmissionTimeout = TimeSpan.FromSeconds(30) });
        using var transmission = connection.TryCreateSendTransmission();
        Assert.NotNull(transmission);

        transmission.AckedMics = Mics.FastSystem - NetConstants.TransmissionTimeoutMics - 1;
        connection.CleanTransmission();
        Assert.False(transmission.IsDisposed);

        transmission.AckedMics = Mics.FastSystem - Mics.FromSeconds(40);
        connection.CleanTransmission();
        Assert.True(transmission.IsDisposed);
        Assert.Equal(0, connection.SendTransmissionsCount);
    }

    [Fact]
    public async Task ResponseChannelReportsTimeoutWithoutAnotherRequest()
    {
        using var connection = this.CreateConnection(new());
        var completion = new TaskCompletionSource<NetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var receiver = connection.TryCreateReceiveTransmission(1, null, new ResponseChannel<int>((result, _) => completion.TrySetResult(result)));
        Assert.NotNull(receiver);

        connection.CleanTransmission();
        Assert.False(completion.Task.IsCompleted);

        receiver.ReceivedOrDisposedMics = Mics.FastSystem - Mics.FromSeconds(10);
        connection.CleanTransmission();
        Assert.Equal(NetResult.Timeout, await completion.Task.WaitAsync(WaitLimit, TestContext.Current.CancellationToken));
        Assert.Equal(0, connection.ReceiveTransmissionsCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdleCleanupKeepsClientConnectionWithPendingRequest(bool pending)
    {
        var terminal = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, this.fixture.NetUnit.NetTerminal);
        using var connection = this.CreateConnection(new() { MinimumConnectionRetentionMics = Mics.FromSeconds(1), TransmissionTimeout = TimeSpan.FromSeconds(20) }, terminal);
        GetField<ClientConnection.GoshujinClass>(terminal, "clientConnections").Add(connection);
        var completion = new TaskCompletionSource<NetResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var receiver = pending ? connection.TryCreateReceiveTransmission(1, completion) : null;

        connection.LastEventMics = Mics.GetSystem() - Mics.FromSeconds(5);
        terminal.Clean();
        Assert.Equal(pending, connection.IsOpen);
        if (pending)
        {
            Assert.False(completion.Task.IsCompleted);

            // The request can no longer succeed. Closing completes it at once instead of at disposal.
            connection.LastEventMics = Mics.GetSystem() - Mics.FromSeconds(25);
            terminal.Clean();
            Assert.True(connection.IsClosed);
            Assert.Equal(NetResult.Closed, (await completion.Task.WaitAsync(WaitLimit, TestContext.Current.CancellationToken)).Result);
        }

        connection.LastEventMics = Mics.GetSystem() - Mics.FromSeconds(15);
        terminal.Clean();
        Assert.True(connection.IsDisposed);
    }

    [Fact]
    public void IdleCleanupKeepsServerConnectionWhileAHandlerMayRun()
    {
        var terminal = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, this.fixture.NetUnit.NetTerminal);
        using var client = this.CreateConnection(new() { MinimumConnectionRetentionMics = Mics.FromSeconds(1), TransmissionTimeout = TimeSpan.FromSeconds(20) }, terminal);
        using var server = new ServerConnection(client) { BidirectionalConnection = default, }; // The side of the client is on another node.
        GetField<ServerConnection.GoshujinClass>(terminal, "serverConnections").Add(server);

        server.LastEventMics = Mics.GetSystem() - Mics.FromSeconds(5);
        terminal.Clean();
        Assert.True(server.IsOpen); // The client still waits for the response until its transmission timeout.

        server.LastEventMics = Mics.GetSystem() - Mics.FromSeconds(25);
        terminal.Clean();
        Assert.True(server.IsClosed);
    }

    [Fact]
    public void FirstGeneRefreshesTheClientReceiver()
    {
        using var connection = this.CreateConnection(new());
        using var receiver = connection.TryCreateReceiveTransmission(1, null);
        using var other = connection.TryCreateReceiveTransmission(2, null);
        Assert.NotNull(receiver);
        Assert.NotNull(other);
        var stale = Mics.FastSystem - Mics.FromSeconds(4);
        receiver.ReceivedOrDisposedMics = stale;

        ReceiveFirstGene(connection, 1);

        // The remaining genes of a response that started late must not be discarded by the cleanup.
        Assert.Equal(NetTransmissionMode.Block, receiver.Mode);
        Assert.True(receiver.ReceivedOrDisposedMics > stale);
        Assert.Same(receiver, GetReceivers(connection)[^1]);
        connection.CloseAllTransmission();
    }

    [Fact]
    public void AbandonedRequestsDoNotOccupyTheServer()
    {
        using var client = this.CreateConnection(new() { MaxTransmissions = 3, TransmissionTimeout = TimeSpan.FromSeconds(30) });
        using var server = new ServerConnection(client);
        ReceiveFirstGene(server, 1);
        ReceiveFirstGene(server, 2);
        ReceiveFirstGene(server, 3);

        // The client keeps its limit, so it has abandoned one of them if it starts another request. It does not tell the server which one, for example after a cancellation.
        ReceiveFirstGene(server, 4);
        ReceiveFirstGene(server, 5);
        ReceiveFirstGene(server, 6);
        Assert.Equal([1u, 2u, 3u, 4u, 5u, 6u], GetReceivers(server).Select(x => x.TransmissionId));

        // The abandoned requests are limited, too.
        ReceiveFirstGene(server, 7);
        Assert.Equal([1u, 2u, 3u, 4u, 5u, 6u], GetReceivers(server).Select(x => x.TransmissionId));

        // Only the one idle for the longest time makes room.
        GetReceivers(server)[0].ReceivedOrDisposedMics = Mics.FastSystem - Mics.FromSeconds(8);
        GetReceivers(server)[1].ReceivedOrDisposedMics = Mics.FastSystem - Mics.FromSeconds(7);
        ReceiveFirstGene(server, 7);
        Assert.Equal([2u, 3u, 4u, 5u, 6u, 7u], GetReceivers(server).Select(x => x.TransmissionId));
        server.CloseAllTransmission();
    }

    [Fact]
    public async Task ResponseReceiverIsKeptWhileTheRequestStreamIsSent()
    {
        using var connection = this.CreateConnection(new() { MaxStreamLength = 1000, MinimumConnectionRetentionMics = Mics.FromSeconds(20) });
        var (result, stream) = connection.SendStreamAndReceive<int>(1000);
        Assert.Equal(NetResult.Success, result);
        var receiver = GetField<ReceiveTransmission>(stream!, "receiveTransmission");

        // The upload takes longer than the timeout, and other requests are made meanwhile.
        receiver.ReceivedOrDisposedMics = Mics.FastSystem - Mics.FromSeconds(10);
        using (connection.TryCreateReceiveTransmission(1, null))
        {
            Assert.False(receiver.IsDisposed);
        }

        // The server may process the request as long as an idle connection is retained.
        stream!.SendTransmission.Dispose();
        stream.SendTransmission.AckedMics = Mics.FastSystem - Mics.FromSeconds(19);
        receiver.ReceivedOrDisposedMics = Mics.FastSystem - Mics.FromSeconds(30);
        connection.CleanTransmission();
        Assert.False(receiver.IsDisposed);

        stream.SendTransmission.AckedMics = Mics.FastSystem - Mics.FromSeconds(21);
        receiver.ReceivedOrDisposedMics = Mics.FastSystem - Mics.FromSeconds(30);
        connection.CleanTransmission();
        Assert.Equal(NetResult.Timeout, receiver.Result);
        Assert.Equal(NetResult.Closed, (await stream.CompleteSendAndReceive(TestContext.Current.CancellationToken)).Result);
    }

    [Fact]
    public async Task ReceivedStreamIsKeptWhileTheReaderConsumesIt()
    {
        using var connection = this.CreateConnection(new() { MaxStreamLength = 1000 });
        using var receiver = connection.TryCreateReceiveTransmission(1, null);
        Assert.NotNull(receiver);
        receiver.SetState_ReceivingStream(1000);
        var stream = new ReceiveStream(receiver, 0, 1000);
        var packet = BytePool.Default.Rent(13).AsMemory(0, 13);
        receiver.ProcessReceive_Gene(DataControl.Valid, 0, packet);
        packet.Return();

        // The sender has nothing more to send, but the reader has not consumed the received data yet.
        receiver.ReceivedOrDisposedMics = Mics.FastSystem - Mics.FromSeconds(10);
        connection.CleanTransmission();
        Assert.Equal((NetResult.Success, 1), await stream.Receive(new byte[1], TestContext.Current.CancellationToken));

        // The reader waits for the sender again.
        receiver.ReceivedOrDisposedMics = Mics.FastSystem - Mics.FromSeconds(10);
        connection.CleanTransmission();
        Assert.Equal((NetResult.Timeout, 0), await stream.Receive(new byte[1], TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WaitingReaderReportsThatTheSenderStopped()
    {
        using var connection = this.CreateConnection(new() { MaxStreamLength = 100_000 });
        using var receiver = connection.TryCreateReceiveTransmission(1, null);
        Assert.NotNull(receiver);
        receiver.SetState_ReceivingStream(100_000);
        var stream = new ReceiveStream(receiver, 0, 100_000);
        var reading = stream.Receive(new byte[50_000], TestContext.Current.CancellationToken);
        var packet = BytePool.Default.Rent(13).AsMemory(0, 13);
        receiver.ProcessReceive_Gene(DataControl.Valid, 0, packet);
        packet.Return();
        Assert.False(reading.IsCompleted);

        // The reader waits for more data than has been received, so the received data does not extend the timeout.
        receiver.ReceivedOrDisposedMics = Mics.FastSystem - Mics.FromSeconds(10);
        connection.CleanTransmission();
        Assert.Equal((NetResult.Timeout, 0), await reading.WaitAsync(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ReceivedStreamIsReleasedAfterTheReaderStops()
    {
        using var connection = this.CreateConnection(new() { MaxStreamLength = 1000 });
        using var receiver = connection.TryCreateReceiveTransmission(1, null);
        Assert.NotNull(receiver);
        receiver.SetState_ReceivingStream(1000);
        var packet = BytePool.Default.Rent(13).AsMemory(0, 13);
        receiver.ProcessReceive_Gene(DataControl.Valid, 0, packet);
        packet.Return();

        receiver.ReceivedOrDisposedMics = Mics.FastSystem - NetConstants.MaxStreamReadStallMics - 1;
        receiver.LastReadMics = receiver.ReceivedOrDisposedMics;
        connection.CleanTransmission();
        Assert.True(receiver.IsDisposed);
    }

    [Fact]
    public async Task TimeSpentIdleIsNotATimeoutOfThePeer()
    {
        using var connection = this.CreateConnection(new() { MaxStreamLength = 1000, TransmissionTimeout = TimeSpan.FromSeconds(1000) });
        using var transmission = new SendTransmission(connection, 42);
        Assert.Equal(NetResult.Success, transmission.SendStream(1000));
        var stream = new SendStream(transmission, 1000, 0);
        transmission.ProcessReceive_KnockResponse(10);
        Assert.Equal(NetResult.Success, await stream.Send(new byte[1], TestContext.Current.CancellationToken));

        // The peer has not acknowledged the previous data and may be lost.
        var stale = Mics.FastSystem - Mics.FromSeconds(500);
        connection.LastEventMics = stale;
        Assert.Equal(NetResult.Success, await stream.Send(new byte[1], TestContext.Current.CancellationToken));
        Assert.Equal(stale, connection.LastEventMics);

        // The peer has acknowledged everything, and the application resumes the stream after a pause.
        transmission.ProcessReceive_AckBlock(10, 2, Span<byte>.Empty, 0);
        Assert.Equal(NetResult.Success, await stream.Send(new byte[1], TestContext.Current.CancellationToken));
        Assert.True(connection.LastEventMics > stale);
        stream.Dispose(true);
    }

    [Fact]
    public async Task BlockResponseToStreamRequestIsAnError()
    {
        using var connection = await this.fixture.NetUnit.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);
        Assert.True(NetHelper.TrySerialize(1, out var request));
        try
        {
            var methodId = GetMethodId<IBasicService>("IncrementInt(int)");
            var rpc = await ((IClientConnectionInternal)connection).RpcSendAndReceiveStream(request, methodId, TestContext.Current.CancellationToken).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            Assert.Null(rpc.Stream);
            Assert.Equal(NetResult.InvalidData, rpc.Result);
        }
        finally
        {
            request.Return();
        }

        this.fixture.NetUnit.Responders.Register(new BlockResponder());
        var block = await connection.SendAndReceiveStream(1d, NetHelper.GetDataId<double, int>(), TestContext.Current.CancellationToken).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
        Assert.Null(block.Stream);
        Assert.Equal(NetResult.InvalidData, block.Result);
    }

    [Fact]
    public async Task MalformedAuthenticationTokenIsRejectedWithoutTimeout()
    {
        using var connection = await this.fixture.NetUnit.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);
        var response = await connection.SendAndReceive<int, NetResult>(1, ConnectionAgreement.AuthenticationTokenId, TestContext.Current.CancellationToken).WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
        Assert.Equal(NetResult.Success, response.Result);
        Assert.Equal(NetResult.InvalidData, response.Value);
    }

    [Fact]
    public void ResponseStreamOnClosedConnectionReportsClosed()
    {
        using var client = this.CreateConnection(new() { MaxStreamLength = 100 });
        using var server = new ServerConnection(client);
        var context = new TransmissionContext(server, 42, 1, 0, default);
        server.ChangeStateInternal(Connection.State.Closed);
        Assert.Equal((NetResult.Closed, null), context.GetSendStream(10));
        Assert.Equal(NetResult.Closed, context.SendAndForget(1));
    }

    [Theory]
    [InlineData("224.0.0.1", false)] // Multicast
    [InlineData("239.255.255.250", false)]
    [InlineData("240.0.0.1", false)] // Reserved
    [InlineData("255.255.255.255", false)] // Broadcast
    [InlineData("192.0.2.1", false)] // Documentation
    [InlineData("198.51.100.1", false)]
    [InlineData("203.0.113.1", false)]
    [InlineData("198.51.101.1", true)]
    [InlineData("203.0.114.1", true)]
    [InlineData("223.255.255.254", true)]
    [InlineData("ff02::1", false)] // Multicast
    [InlineData("ff0e::1", false)]
    [InlineData("2001:4860::1", true)]
    public void OnlyUnicastPublicAddressesAreValid(string address, bool valid)
    {
        Assert.Equal(valid, NetAddress.Validate(IPAddress.Parse(address)));
        Assert.Equal(valid, new NetAddress(IPAddress.Parse(address), 12345).Validate());
    }

    [Fact]
    public async Task ReleasedTransmissionWakesTheNextRequest()
    {
        using var connection = this.CreateConnection(new() { MaxTransmissions = 1 });
        var current = connection.TryCreateSendTransmission();
        Assert.NotNull(current);
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < Handoffs; i++)
        {
            var waiting = connection.TryCreateSendTransmission(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken).AsTask();
            Assert.False(waiting.IsCompleted);
            current.Dispose();
            var next = await waiting.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);
            Assert.NotNull(next.Transmission);
            Assert.Equal(1, connection.SendTransmissionsCount);
            current = next.Transmission;
        }

        current.Dispose();
        Assert.True(Stopwatch.GetElapsedTime(started) < HandoffLimit, Stopwatch.GetElapsedTime(started).ToString());
    }

    [Fact]
    public async Task ArrivingDataWakesTheStreamReader()
    {
        using var connection = this.CreateConnection(new() { MaxStreamLength = 1000 });
        using var transmission = new ReceiveTransmission(connection, 42, null, null);
        transmission.SetState_ReceivingStream(1000);
        var stream = new ReceiveStream(transmission, 0, 1000);
        var buffer = new byte[1];
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < Handoffs; i++)
        {
            var reading = stream.Receive(buffer, TestContext.Current.CancellationToken);
            Assert.False(reading.IsCompleted);
            var length = i == 0 ? 13 : 1;
            var packet = BytePool.Default.Rent(length).AsMemory(0, length);
            packet.Span.Fill((byte)(i + 1));
            transmission.ProcessReceive_Gene(DataControl.Valid, i, packet);
            packet.Return();
            Assert.Equal((NetResult.Success, 1), await reading.WaitAsync(WaitLimit, TestContext.Current.CancellationToken));
            Assert.Equal(i + 1, buffer[0]);
        }

        Assert.True(Stopwatch.GetElapsedTime(started) < HandoffLimit, Stopwatch.GetElapsedTime(started).ToString());
    }

    [Fact]
    public async Task DisposalWakesTheStreamReader()
    {
        using var connection = this.CreateConnection(new() { MaxStreamLength = 1000 });
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < Handoffs; i++)
        {
            using var transmission = new ReceiveTransmission(connection, 42, null, null);
            transmission.SetState_ReceivingStream(1000);
            var stream = new ReceiveStream(transmission, 0, 1000);
            var reading = stream.Receive(new byte[1], TestContext.Current.CancellationToken);
            Assert.False(reading.IsCompleted);
            transmission.DisposeTransmission();
            Assert.Equal((NetResult.Closed, 0), await reading.WaitAsync(WaitLimit, TestContext.Current.CancellationToken));
        }

        Assert.True(Stopwatch.GetElapsedTime(started) < HandoffLimit, Stopwatch.GetElapsedTime(started).ToString());
    }

    [Fact]
    public async Task OpeningWindowWakesTheStreamWriter()
    {
        using var connection = this.CreateConnection(new() { MaxStreamLength = 1000 });
        using var transmission = new SendTransmission(connection, 42);
        Assert.Equal(NetResult.Success, transmission.SendStream(1000));
        var stream = new SendStream(transmission, 1000, 0);
        Assert.Equal(2, transmission.MaxReceivePosition);
        Assert.Equal(NetResult.Success, await stream.Send(new byte[1], TestContext.Current.CancellationToken));
        Assert.Equal(NetResult.Success, await stream.Send(new byte[1], TestContext.Current.CancellationToken));

        var started = Stopwatch.GetTimestamp();
        for (var i = 1; i <= Handoffs; i++)
        {
            var writing = stream.Send(new byte[1], TestContext.Current.CancellationToken);
            Assert.False(writing.IsCompleted);
            transmission.ProcessReceive_AckBlock(i + 2, i, Span<byte>.Empty, 0);
            Assert.Equal(NetResult.Success, await writing.WaitAsync(WaitLimit, TestContext.Current.CancellationToken));
        }

        Assert.True(Stopwatch.GetElapsedTime(started) < HandoffLimit, Stopwatch.GetElapsedTime(started).ToString());
        stream.Dispose(true);
    }

    [Fact]
    public async Task ReaderReportsTheFreedWindowToTheWriter()
    {// The window is much smaller than the stream, so the writer depends on prompt window updates.
        using var connection = await this.fixture.NetUnit.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);
        var service = connection.GetService<IStreamService>();
        var data = new byte[(int)NetFixture.MaxStreamLength];
        RandomVault.Xoshiro.NextBytes(data);
        var stream = await service.PutAndGetHash(data.Length);
        Assert.NotNull(stream);
        var started = Stopwatch.GetTimestamp();
        for (var position = 0; position < data.Length; position += 50_000)
        {
            Assert.Equal(NetResult.Success, await stream.Send(data.AsMemory(position, Math.Min(50_000, data.Length - position)), TestContext.Current.CancellationToken));
        }

        var response = await stream.CompleteSendAndReceive(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        Assert.Equal(NetResult.Success, response.Result);
        Assert.Equal(XxHash3.Hash64(data), response.Value);
        Assert.True(connection.IsOpen, Stopwatch.GetElapsedTime(started).ToString());
    }

    private static T GetField<T>(object target, string name)
    {
        for (var type = target.GetType(); type is not null; type = type.BaseType)
        {
            if (type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic) is { } field)
            {
                return (T)field.GetValue(target)!;
            }
        }

        throw new MissingFieldException(target.GetType().FullName, name);
    }

    private static List<ReceiveTransmission> GetReceivers(Connection connection)
    {
        var list = new List<ReceiveTransmission>();
        foreach (var x in GetField<UnorderedLinkedList<ReceiveTransmission>>(connection, "receiveReceivedList"))
        {
            list.Add(x);
        }

        return list;
    }

    private static void ReceiveFirstGene(Connection connection, uint transmissionId)
    {// The first packet of a block with five genes.
        var length = FirstGeneFrame.LengthExcludingFrameType + FirstGeneFrame.MaxGeneLength;
        var packet = BytePool.Default.Rent(length).AsMemory(0, length);
        packet.Span.Clear();
        BitConverter.TryWriteBytes(packet.Span.Slice(2), transmissionId);
        BitConverter.TryWriteBytes(packet.Span.Slice(6), (ushort)DataControl.Valid);
        BitConverter.TryWriteBytes(packet.Span.Slice(12), 5); // TotalGene
        connection.ProcessReceive_FirstGene(packet);
        packet.Return();
    }

    private static ulong GetMethodId<TService>(string signature)
        => ((ulong)StaticNetService.GetServiceId<TService>() << 32) | (uint)FarmHash.Hash64($"{typeof(TService).FullName}.{signature}");

    private ClientConnection CreateConnection(ConnectionAgreement agreement, ConnectionTerminal? connectionTerminal = null)
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var connection = new ClientConnection(terminal.PacketTerminal, connectionTerminal ?? terminal.ConnectionTerminal, 12345, Alternative.NetNode, new(0, new IPEndPoint(IPAddress.Loopback, 12345)));
        connection.Initialize(agreement, new byte[Connection.EmbryoSize]);
        return connection;
    }

    private sealed class BlockResponder : SyncResponder<double, int>
    {
        public override NetResultAndValue<int> RespondSync(double value)
            => new(1);
    }
}
