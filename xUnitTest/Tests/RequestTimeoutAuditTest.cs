// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using Arc.Collections;
using Arc.Unit;
using Microsoft.Extensions.DependencyInjection;
using Netsphere;
using Netsphere.Core;
using Netsphere.Internal;
using Netsphere.Packet;
using Xunit;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// Covers how long a request waits while the peer makes progress, the retransmission interval after a response,
/// the knocks of a stream writer under a short timeout, and the destination of priority frames.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class RequestTimeoutAuditTest
{
    private const int ResponseValue = 123;

    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);

    private readonly NetFixture fixture;

    public RequestTimeoutAuditTest(NetFixture fixture) => this.fixture = fixture;

    public enum Operation
    {
        Send,
        SendAndReceive,
        SendAndReceiveStream,
        Rpc,
        RpcStream,
    }

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    #region Request

    [Theory]
    [InlineData(Operation.Send)]
    [InlineData(Operation.SendAndReceive)]
    [InlineData(Operation.SendAndReceiveStream)]
    [InlineData(Operation.Rpc)]
    [InlineData(Operation.RpcStream)]
    public async Task RequestContinuesWhileThePeerAcknowledgesIt(Operation operation)
    {
        var timeout = TimeSpan.FromMilliseconds(200);
        using var connection = this.CreateConnection(new() { TransmissionTimeout = timeout, MaxBlockSize = 100_000, MaxStreamLength = 1_000, MaxTransmissions = 10, }, this.CreateConnectionTerminal());
        Assert.True(NetHelper.TrySerialize(new byte[50_000], out var request));
        try
        {
            var call = Call(connection, operation, request);
            var send = Assert.Single(GetSenders(connection));
            Assert.Equal(NetTransmissionMode.Block, send.Mode);
            var receiver = operation == Operation.Send ? null : Assert.Single(GetReceivers(connection));

            // The peer acknowledges the request part by part. The latest acknowledgement is dated ahead, so that the test does not depend on its own pace.
            Acknowledge(connection, send.TransmissionId, 3);
            send.AckedMics = Mics.FastSystem + Mics.FromSeconds(30);
            await Task.Delay(timeout * 3, TestToken);
            Assert.False(call.IsCompleted);

            if (receiver is not null)
            {// The response cannot start before the request has arrived, so the cleanup keeps the receiver of the response.
                receiver.ReceivedOrDisposedMics = Mics.FastSystem - Mics.FromSeconds(10);
                connection.CleanTransmission();
                Assert.False(receiver.IsDisposed);
                Assert.False(call.IsCompleted);
            }

            Acknowledge(connection, send.TransmissionId, send.GeneSerialMax);
            Assert.True(send.IsDisposed);
            if (receiver is not null)
            {
                Respond(connection, receiver.TransmissionId, operation is Operation.SendAndReceiveStream or Operation.RpcStream);
            }

            Assert.Equal(NetResult.Success, await call.WaitAsync(WaitLimit, TestToken));
            Assert.Equal(0, connection.SendTransmissionsCount);
        }
        finally
        {
            request.Return();
            connection.CloseAllTransmission();
        }
    }

    [Theory]
    [InlineData(Operation.Send, false)]
    [InlineData(Operation.SendAndReceive, false)]
    [InlineData(Operation.SendAndReceive, true)]
    [InlineData(Operation.SendAndReceiveStream, true)]
    [InlineData(Operation.Rpc, true)]
    [InlineData(Operation.RpcStream, true)]
    public async Task RequestWithoutFurtherProgressTimesOut(Operation operation, bool delivered)
    {
        var timeout = TimeSpan.FromMilliseconds(200);
        using var connection = this.CreateConnection(new() { TransmissionTimeout = timeout, MaxBlockSize = 100_000, MaxStreamLength = 1_000, MaxTransmissions = 10, }, this.CreateConnectionTerminal());
        Assert.True(NetHelper.TrySerialize(new byte[50_000], out var request));
        try
        {
            var call = Call(connection, operation, request);
            var send = Assert.Single(GetSenders(connection));
            var receiver = operation == Operation.Send ? null : Assert.Single(GetReceivers(connection));

            // The peer acknowledges a part of the request or all of it, and then nothing follows.
            Acknowledge(connection, send.TransmissionId, delivered ? send.GeneSerialMax : 3);
            if (receiver is not null)
            {// The cleanup moves the time of a receiver that it keeps. That is not progress of the peer.
                receiver.ReceivedOrDisposedMics = Mics.FastSystem + Mics.FromSeconds(30);
            }

            Assert.Equal(NetResult.Timeout, await call.WaitAsync(WaitLimit, TestToken));
            Assert.Equal(0, connection.SendTransmissionsCount);
            Assert.True(receiver is null || receiver.IsDisposed);
        }
        finally
        {
            request.Return();
            connection.CloseAllTransmission();
        }
    }

    [Fact]
    public async Task ArrivingResponseExtendsTheWait()
    {
        var timeout = TimeSpan.FromMilliseconds(200);
        using var connection = this.CreateConnection(new() { MaxBlockSize = 100_000, }, this.CreateConnectionTerminal());
        try
        {
            using var request = connection.TryCreateSendTransmission();
            Assert.NotNull(request);
            var completion = new TaskCompletionSource<NetResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var receiver = connection.TryCreateReceiveTransmission(request.TransmissionId, completion, requestStream: request);
            Assert.NotNull(receiver);
            var waiting = receiver.Wait(completion.Task, timeout, TestToken, timeout);

            // The first of five datagrams of the response arrives. The following ones are dated ahead, so that the test does not depend on its own pace.
            ReceiveFirstGene(connection, receiver.TransmissionId, 5, new byte[FirstGeneFrame.MaxGeneLength]);
            Assert.Equal(NetTransmissionMode.Block, receiver.Mode);
            Assert.True(receiver.ReceivedOrDisposedMics > 0);
            receiver.ReceivedOrDisposedMics = Mics.FastSystem + Mics.FromSeconds(30);
            await Task.Delay(timeout * 3, TestToken);
            Assert.False(waiting.IsCompleted);

            completion.SetResult(new(NetResult.Success, 1, 0, default));
            Assert.Equal(1ul, (await waiting.WaitAsync(WaitLimit, TestToken)).DataId);
        }
        finally
        {
            connection.CloseAllTransmission();
        }
    }

    [Fact]
    public async Task ACallbackRequestContinuesWhileThePeerAcknowledgesIt()
    {
        using var connection = this.CreateConnection(new() { MaxBlockSize = 100_000, MinimumConnectionRetentionMics = Mics.FromSeconds(60), }, this.CreateConnectionTerminal());
        try
        {
            // The peer has acknowledged a part of the request, and the transfer takes longer than the timeout.
            var (send, receiver, channel) = Call();
            Acknowledge(connection, send.TransmissionId, 3);
            receiver.ReceivedOrDisposedMics = Mics.FastSystem - Mics.FromSeconds(10);
            connection.CleanTransmission();
            Assert.False(receiver.IsDisposed);
            Assert.False(channel.Result.IsCompleted);
            Acknowledge(connection, send.TransmissionId, send.GeneSerialMax);
            Assert.True(send.IsDisposed);
            Respond(connection, receiver.TransmissionId, false);
            Assert.Equal(NetResult.Success, await channel.Result.WaitAsync(WaitLimit, TestToken));

            // The peer has received the request and does not respond. The limit is the timeout, not the retention of an idle connection.
            (send, receiver, channel) = Call();
            Acknowledge(connection, send.TransmissionId, send.GeneSerialMax);
            var stale = Mics.FastSystem - connection.MaxIdleTransmissionMics - Mics.FromSeconds(1);
            send.AckedMics = stale;
            receiver.ReceivedOrDisposedMics = stale;
            connection.CleanTransmission();
            Assert.Equal(NetResult.Timeout, await channel.Result.WaitAsync(WaitLimit, TestToken));

            // The peer does not answer at all.
            (send, receiver, channel) = Call();
            send.AckedMics = stale;
            receiver.ReceivedOrDisposedMics = stale;
            connection.CleanTransmission();
            Assert.Equal(NetResult.Timeout, await channel.Result.WaitAsync(WaitLimit, TestToken));
        }
        finally
        {
            connection.CloseAllTransmission();
        }

        (SendTransmission Send, ReceiveTransmission Receiver, CallbackChannel Channel) Call()
        {
            var channel = new CallbackChannel();
            var request = BytePool.Default.Rent(50_000).AsMemory(0, 50_000);
            ((IClientConnectionInternal)connection).RpcSendAndReceive2(request, 1, channel);
            request.Return();
            var send = Assert.Single(GetSenders(connection));
            return (send, GetReceivers(connection).Single(x => x.TransmissionId == send.TransmissionId), channel);
        }
    }

    [Fact]
    public async Task StalledResponseEndsTheWait()
    {
        var timeout = TimeSpan.FromMilliseconds(200);
        using var connection = this.CreateConnection(new() { MaxBlockSize = 100_000, }, this.CreateConnectionTerminal());
        try
        {
            using var request = connection.TryCreateSendTransmission();
            Assert.NotNull(request);
            var completion = new TaskCompletionSource<NetResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var receiver = connection.TryCreateReceiveTransmission(request.TransmissionId, completion, requestStream: request);
            Assert.NotNull(receiver);
            var waiting = receiver.Wait(completion.Task, timeout, TestToken, timeout);

            // Nothing follows the first datagram of the response. The wait ends, although the request has not been released.
            await Task.Delay(20, TestToken);
            ReceiveFirstGene(connection, receiver.TransmissionId, 5, new byte[FirstGeneFrame.MaxGeneLength]);
            Assert.Equal(NetTransmissionMode.Block, receiver.Mode);
            Assert.Same(waiting, await Task.WhenAny(waiting, Task.Delay(WaitLimit, TestToken)));
            await Assert.ThrowsAsync<TimeoutException>(() => waiting);
        }
        finally
        {
            connection.CloseAllTransmission();
        }
    }

    [Fact]
    public void StartedResponseFollowsItsOwnTimeLimits()
    {
        using var connection = this.CreateConnection(new() { MaxBlockSize = 100_000, MaxStreamLength = 1_000, }, this.CreateConnectionTerminal());
        try
        {
            using var request = connection.TryCreateSendTransmission();
            Assert.NotNull(request);
            using var pending = connection.TryCreateReceiveTransmission(1, null, requestStream: request);
            using var block = connection.TryCreateReceiveTransmission(2, null, requestStream: request);
            using var stream = connection.TryCreateReceiveTransmission(3, null, requestStream: request);
            Assert.NotNull(pending);
            Assert.NotNull(block);
            Assert.NotNull(stream);
            ReceiveFirstGene(connection, block.TransmissionId, 5, new byte[FirstGeneFrame.MaxGeneLength]);
            ReceiveFirstGene(connection, stream.TransmissionId, 0, new byte[1]);
            Assert.Equal(NetTransmissionMode.Block, block.Mode);
            Assert.Equal(NetTransmissionMode.Stream, stream.Mode);

            // The request is still being sent. That keeps the receiver of a response that has not started, but not a response that stopped halfway.
            var stale = Mics.FastSystem - Mics.FromSeconds(10);
            pending.ReceivedOrDisposedMics = stale;
            block.ReceivedOrDisposedMics = stale;
            stream.ReceivedOrDisposedMics = stale;
            connection.CleanTransmission();
            Assert.False(pending.IsDisposed);
            Assert.Equal(NetResult.Timeout, block.Result);
            Assert.False(stream.IsDisposed); // Its reader has not consumed the received data yet.

            // The reader of the response stream has stopped.
            stale = Mics.FastSystem - NetConstants.MaxStreamReadStallMics - 1;
            pending.ReceivedOrDisposedMics = stale;
            stream.ReceivedOrDisposedMics = stale;
            stream.LastReadMics = stale;
            connection.CleanTransmission();
            Assert.Equal(NetResult.Timeout, stream.Result);
            Assert.False(pending.IsDisposed);
        }
        finally
        {
            connection.CloseAllTransmission();
        }
    }

    #endregion

    #region Backoff

    [Theory]
    [InlineData(0, 1)] // The request was sent once: its response shows that the path works.
    [InlineData(1, 8)] // The request was sent again a moment ago: the response answers an earlier datagram, which says nothing about the timeout (Karn's algorithm).
    [InlineData(2, 8)] // The response belongs to another request.
    [InlineData(3, 1)] // The request was sent again a round trip ago: like the acknowledgement of such a gene, the response ends the backoff, so that heavy loss does not keep the longest interval.
    public async Task ResponseEndsTheBackoffLikeAnAcknowledgement(int scenario, int expected)
    {
        using var connection = this.CreateConnection(new() { MaxTransmissions = 10, }, this.CreateConnectionTerminal());
        connection.CongestionControl = new NoCongestionControl(); // No thread processes it, so that only the test sends again.
        connection.AddRtt(1_000_000); // A response counts as too early for 750 milliseconds after the request was sent again.
        var sender = this.CreateSender();
        try
        {
            using var send = connection.TryCreateSendTransmission();
            Assert.NotNull(send);
            var completion = new TaskCompletionSource<NetResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var receiver = connection.TryCreateReceiveTransmission(scenario == 2 ? send.TransmissionId ^ 1 : send.TransmissionId, completion);
            Assert.NotNull(receiver);
            var block = BytePool.Default.Rent(16).AsMemory(0, 16);
            Assert.Equal(NetResult.Success, send.SendBlock(0, 1, block, null));
            block.Return();
            send.ProcessSingleSend(sender);
            var gene = GetField<SendGene>(send, "gene0");
            Assert.Equal(SendGene.State.Sent, gene.CurrentState);
            if (scenario == 1 || scenario == 3)
            {
                var sentMics = typeof(SendGene).GetField("<SentMics>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!;
                sentMics.SetValue(gene, Mics.FastSystem - Mics.FromSeconds(10));
                Assert.True(gene.Resend_NotThreadSafe(sender, 0));
                Assert.Equal(SendGene.State.Resent, gene.CurrentState);
                if (scenario == 3)
                {// The round trip takes a second: after 900 milliseconds the response may answer the last datagram.
                    sentMics.SetValue(gene, Mics.FastSystem - 900_000);
                }
            }

            // Earlier requests were lost. With deferred acknowledgements the response arrives before the acknowledgement of the request.
            connection.Taichi = 8;
            Respond(connection, receiver.TransmissionId, false);
            Assert.Equal(expected, connection.Taichi);
            (await completion.Task.WaitAsync(WaitLimit, TestToken)).Return();
        }
        finally
        {
            connection.CloseAllTransmission();
            sender.Stop();
        }
    }

    [Theory]
    [InlineData(0, 1)] // No acknowledgement arrived: nothing is known.
    [InlineData(1, 1)] // The acknowledgement that every request gets.
    [InlineData(2, 8)] // The peer received the request twice: it was sent again although it had arrived. From now on only a gene that was sent once ends the backoff.
    public async Task AcknowledgementsAfterTheResponseShowANeedlessRetransmission(int acknowledgements, int expected)
    {
        using var connection = this.CreateConnection(new() { MaxTransmissions = 10, }, this.CreateConnectionTerminal());
        connection.CongestionControl = new NoCongestionControl(); // No thread processes it, so that only the test sends again.
        var sender = this.CreateSender();
        try
        {
            var send = connection.TryCreateSendTransmission();
            Assert.NotNull(send);
            var completion = new TaskCompletionSource<NetResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var receiver = connection.TryCreateReceiveTransmission(send.TransmissionId, completion);
            Assert.NotNull(receiver);
            var block = BytePool.Default.Rent(16).AsMemory(0, 16);
            Assert.Equal(NetResult.Success, send.SendBlock(0, 1, block, null));
            block.Return();
            send.ProcessSingleSend(sender);
            var gene = GetField<SendGene>(send, "gene0");
            var sentMics = typeof(SendGene).GetField("<SentMics>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!;
            sentMics.SetValue(gene, Mics.FastSystem - Mics.FromSeconds(10));
            Assert.True(gene.Resend_NotThreadSafe(sender, 0));
            sentMics.SetValue(gene, Mics.FastSystem - 90_000);

            // With deferred acknowledgements the response arrives first, and the caller releases the request. Its acknowledgements find no transmission.
            var transmissionId = send.TransmissionId;
            Respond(connection, receiver.TransmissionId, false);
            (await completion.Task.WaitAsync(WaitLimit, TestToken)).Return();
            send.Dispose();
            for (var i = 0; i < acknowledgements; i++)
            {
                AcknowledgeBurst(connection, transmissionId);
            }

            // The acknowledgement of a gene that was sent again a round trip ago ends the backoff, unless a needless retransmission has been noticed.
            connection.Taichi = 8;
            connection.ProcessAcknowledged(2, Mics.FastSystem - 90_000, true);
            Assert.Equal(expected, connection.Taichi);
        }
        finally
        {
            connection.CloseAllTransmission();
            sender.Stop();
        }
    }

    #endregion

    #region Stream

    [Fact]
    public async Task KnockIntervalStaysBelowAShortTransmissionTimeout()
    {
        var packets = this.CreatePacketTerminal();
        using var connection = this.CreateConnection(new() { MaxStreamLength = 1_000, TransmissionTimeout = TimeSpan.FromMilliseconds(100), }, this.CreateConnectionTerminal(), packets);
        try
        {
            var (result, stream) = connection.SendStream(100);
            Assert.Equal(NetResult.Success, result);
            Assert.Equal(NetResult.Success, await stream!.Send(new byte[1], TestToken));
            Assert.Equal(NetResult.Success, await stream.Send(new byte[1], TestToken));

            // The window of two datagrams is full. Only the pace of the knocks is observed here, so the peer is taken to answer all of them.
            connection.LastEventMics = Mics.FastSystem + Mics.FromSeconds(100);
            var pending = stream.Send(new byte[1], TestToken);
            var started = Stopwatch.GetTimestamp();
            while (PacketTerminalAccess.GetPackets(packets).Length < 8 && Stopwatch.GetElapsedTime(started) < WaitLimit)
            {
                await Task.Delay(10, TestToken);
            }

            var elapsed = Stopwatch.GetElapsedTime(started);
            Assert.False(pending.IsCompleted);
            stream.Dispose(true);
            Assert.Equal(NetResult.Closed, await pending.WaitAsync(WaitLimit, TestToken));

            // The interval is at most half of the timeout, 50 ms, so the 8th knock is sent after 350 ms. Doubling the interval up to one second
            // sends it after 4.5 seconds, and the answer to a knock is then older than the timeout when the connection is checked.
            Assert.True(elapsed < TimeSpan.FromSeconds(2), elapsed.ToString());
        }
        finally
        {
            packets.Stop();
        }
    }

    [Fact]
    public async Task SlowReaderDoesNotCloseAConnectionWithAShortTimeout()
    {
        this.fixture.NetUnit.Services.EnableNetService<IRequestTimeoutAuditTestService>();
        using var connection = await this.fixture.NetUnit.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);

        // The server starts to read after 1.2 seconds, and its window is a third of the stream.
        var data = new byte[3_000_000];
        var stream = await connection.GetService<IRequestTimeoutAuditTestService>().PutSlow(1_200, data.Length);
        Assert.NotNull(stream);
        var original = connection.Agreement.TransmissionTimeout;
        connection.Agreement.TransmissionTimeout = TimeSpan.FromMilliseconds(300);
        try
        {
            // The server answers every knock, so it is not lost.
            Assert.Equal(NetResult.Success, await stream.Send(data, TestToken).WaitAsync(TimeSpan.FromSeconds(20), TestToken));
            Assert.True(connection.IsOpen);
        }
        finally
        {
            connection.Agreement.TransmissionTimeout = original;
        }

        var response = await stream.CompleteSendAndReceive(TestToken).WaitAsync(TimeSpan.FromSeconds(20), TestToken);
        Assert.Equal(NetResult.Success, response.Result);
        Assert.Equal(NetResult.Success, response.Value);
    }

    #endregion

    #region PriorityFrame

    [Fact]
    public void PriorityFramesAreSentToTheEndpointOfTheConnection()
    {
        var packets = this.CreatePacketTerminal();
        using var connection = this.CreateConnection(new(), this.CreateConnectionTerminal(), packets);
        try
        {
            // The address of the node differs from the endpoint in this test. The datagrams of the transmissions go to the endpoint as well.
            connection.SendReceivePosition(1, 1);
            connection.SendCloseFrame(default);
            var items = PacketTerminalAccess.GetPackets(packets);
            Assert.Equal(2, items.Length);
            Assert.All(items, x => Assert.Same(connection.DestinationEndpoint.EndPoint, x.EndPoint));
        }
        finally
        {
            packets.Stop();
        }
    }

    #endregion

    private static async Task<NetResult> Call(ClientConnection connection, Operation operation, BytePool.RentedMemory request)
    {// Starts a request with a block of about 40 datagrams, and checks the response that Respond() delivers.
        var data = new byte[50_000];
        switch (operation)
        {
            case Operation.Send:
                return await connection.Send(data, 1, TestToken);

            case Operation.SendAndReceive:
                var response = await connection.SendAndReceive<byte[], int>(data, 1, TestToken);
                Assert.Equal(response.IsSuccess ? ResponseValue : 0, response.Value);
                return response.Result;

            case Operation.SendAndReceiveStream:
                var streamResponse = await connection.SendAndReceiveStream(data, 1, TestToken);
                Assert.Equal(streamResponse.Result == NetResult.Success, streamResponse.Stream is not null);
                return streamResponse.Result;

            case Operation.Rpc:
                var rpc = await ((IClientConnectionInternal)connection).RpcSendAndReceive(request, 1, TestToken);
                if (rpc.Result == NetResult.Success)
                {
                    Assert.True(NetHelper.TryDeserialize<int>(rpc.Value, out var value));
                    Assert.Equal(ResponseValue, value);
                }

                rpc.Value.Return();
                return rpc.Result;

            default:
                var rpcStream = await ((IClientConnectionInternal)connection).RpcSendAndReceiveStream(request, 1, TestToken);
                Assert.Equal(rpcStream.Result == NetResult.Success, rpcStream.Stream is not null);
                return rpcStream.Result;
        }
    }

    private static void AcknowledgeBurst(Connection connection, uint transmissionId)
    {// The acknowledgement of a burst: int -1, uint TransmissionId.
        var frame = BytePool.Default.Rent(8).AsMemory(0, 8);
        BitConverter.TryWriteBytes(frame.Span, -1);
        BitConverter.TryWriteBytes(frame.Span.Slice(4), transmissionId);
        connection.ProcessReceive_Ack(frame);
        frame.Return();
    }

    private static void Acknowledge(Connection connection, uint transmissionId, int successiveReceivedPosition)
    {// A cumulative acknowledgement of a block: int MaxReceivePosition, uint TransmissionId, int SuccessiveReceivedPosition, ushort NumberOfPairs.
        var frame = BytePool.Default.Rent(14).AsMemory(0, 14);
        frame.Span.Clear();
        BitConverter.TryWriteBytes(frame.Span, 1_000);
        BitConverter.TryWriteBytes(frame.Span.Slice(4), transmissionId);
        BitConverter.TryWriteBytes(frame.Span.Slice(8), successiveReceivedPosition);
        connection.ProcessReceive_Ack(frame);
        frame.Return();
    }

    private static void Respond(Connection connection, uint transmissionId, bool stream)
    {// A complete response: a block of one datagram, or the start of a stream.
        Assert.True(NetHelper.TrySerialize(ResponseValue, out var value));
        ReceiveFirstGene(connection, transmissionId, stream ? 0 : 1, stream ? default : value.Span);
        value.Return();
    }

    private static void ReceiveFirstGene(Connection connection, uint transmissionId, int totalGenes, ReadOnlySpan<byte> data)
    {// The first datagram of a block with the specified number of datagrams, or of a stream of up to 100 bytes if the number is 0.
        var length = FirstGeneFrame.LengthExcludingFrameType + data.Length;
        var packet = BytePool.Default.Rent(length).AsMemory(0, length);
        var span = packet.Span;
        span.Clear();
        BitConverter.TryWriteBytes(span, (ushort)(totalGenes == 0 ? 1 : 0)); // TransmissionMode
        BitConverter.TryWriteBytes(span.Slice(2), transmissionId);
        BitConverter.TryWriteBytes(span.Slice(6), (ushort)DataControl.Valid);
        if (totalGenes == 0)
        {
            BitConverter.TryWriteBytes(span.Slice(12), 100L); // MaxStreamLength
        }
        else
        {
            BitConverter.TryWriteBytes(span.Slice(12), totalGenes);
        }

        data.CopyTo(span.Slice(FirstGeneFrame.LengthExcludingFrameType));
        connection.ProcessReceive_FirstGene(packet);
        packet.Return();
    }

    private sealed class CallbackChannel : IResponseChannelInternal
    {
        private readonly TaskCompletionSource<NetResult> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<NetResult> Result => this.completion.Task;

        public void Invoke(NetResult result) => this.completion.SetResult(result);

        public void Invoke(NetResponse response) => this.completion.SetResult(response.Result); // The caller owns the memory.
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

    private static SendTransmission[] GetSenders(Connection connection)
        => [.. GetField<SendTransmission.GoshujinClass>(connection, "sendTransmissions")];

    private static ReceiveTransmission[] GetReceivers(Connection connection)
        => [.. GetField<ReceiveTransmission.GoshujinClass>(connection, "receiveTransmissions")];

    private ClientConnection CreateConnection(ConnectionAgreement agreement, ConnectionTerminal? connections = null, PacketTerminal? packets = null)
    {// The connection is not registered, and nothing answers at its endpoint.
        var terminal = this.fixture.NetUnit.NetTerminal;
        var connection = new ClientConnection(packets ?? terminal.PacketTerminal, connections ?? terminal.ConnectionTerminal, 12345, Alternative.NetNode, new(0, new IPEndPoint(IPAddress.Loopback, 12345)));
        connection.Initialize(agreement, new byte[Connection.EmbryoSize]);
        return connection;
    }

    private ConnectionTerminal CreateConnectionTerminal()
        => new(this.fixture.NetUnit.ServiceProvider, this.fixture.NetUnit.NetTerminal); // No thread processes it: nothing is sent, resent or cleaned.

    private PacketTerminal CreatePacketTerminal()
        => new(this.fixture.NetUnit.NetBase, this.fixture.NetUnit.NetTerminal, this.fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>().RootLogService.GetLogger<PacketTerminal>());

    private NetSender CreateSender()
    {// A sender that only queues the datagrams.
        var terminal = this.fixture.NetUnit.NetTerminal;
        var sender = new NetSender(terminal, terminal.NetBase, this.fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>().RootLogService.GetLogger<NetSender>());
        typeof(NetSender).GetMethod("Prepare", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sender, null);
        return sender;
    }
}
