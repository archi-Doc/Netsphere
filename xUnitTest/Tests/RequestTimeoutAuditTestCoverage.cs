// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections;
using System.Net;
using System.Reflection;
using System.Threading.Channels;
using Arc.Collections;
using Arc.Unit;
using Microsoft.Extensions.DependencyInjection;
using Netsphere;
using Netsphere.Core;
using Netsphere.Packet;
using Xunit;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// Covers paths of requests and streams that no other test reached: deferred acknowledgements, a block that is only sent,
/// giving up the wait for a transmission, a stream writer without an answer, and a completion without a response.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class RequestTimeoutAuditTestCoverage
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TransferLimit = TimeSpan.FromSeconds(20);

    private readonly NetFixture fixture;

    public RequestTimeoutAuditTestCoverage(NetFixture fixture) => this.fixture = fixture;

    public enum Reason
    {
        Cancel,
        Close,
        Timeout,
    }

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(16, true)]
    [InlineData(4, false)] // Fewer than 10 transmissions: every burst is acknowledged at once.
    public async Task BurstAcknowledgementsCompleteEveryTransmission(int maxTransmissions, bool deferred)
    {
        var connections = this.CreateConnectionTerminal();
        var packets = this.CreatePacketTerminal();
        using var client = this.CreateConnection(new() { MaxTransmissions = (uint)maxTransmissions, }, connections, packets);
        using var server = new ServerConnection(client);
        var sender = this.CreateSender();
        try
        {
            var completions = new List<TaskCompletionSource<NetResult>>();
            for (var i = 0; i < 3; i++)
            {
                var transmission = client.TryCreateSendTransmission();
                Assert.NotNull(transmission);
                completions.Add(new(TaskCreationOptions.RunContinuationsAsynchronously));
                var block = BytePool.Default.Rent(100).AsMemory(0, 100);
                Assert.Equal(NetResult.Success, transmission.SendBlock(0, SinkResponder.Id + 1, block, completions[i])); // No responder has this id.
                block.Return();
                Deliver(server, GetField<SendGene>(transmission, "gene0").Packet);
            }

            Assert.All(completions, x => Assert.False(x.Task.IsCompleted));
            if (deferred)
            {
                Assert.Equal(3, server.AckQueue!.Count);
                Assert.Empty(PacketTerminalAccess.GetPackets(packets));

                // The delay has passed: one datagram acknowledges the three transmissions.
                server.AckMics = 0;
                connections.AckQueue.ProcessSend(sender);
                Assert.Equal(3, server.AckQueue!.Count); // They are acknowledged once more: see AckRepeatTest.
                var queue = GetField<Queue<NetSender.Item>>(sender, "itemsIpv4");
                Assert.True(queue.TryDequeue(out var item));
                Assert.Empty(queue);
                Assert.Same(server.DestinationEndpoint.EndPoint, item.EndPoint);
                client.ProcessReceive(item.MemoryOwner);
                item.MemoryOwner.Return();
            }
            else
            {
                Assert.Null(server.AckQueue);
                var items = PacketTerminalAccess.GetPackets(packets);
                Assert.Equal(3, items.Length);
                foreach (var x in items)
                {
                    Deliver(client, x.MemoryOwner);
                }
            }

            foreach (var x in completions)
            {
                Assert.Equal(NetResult.Success, await x.Task.WaitAsync(WaitLimit, TestToken));
            }

            Assert.Equal(0, client.SendTransmissionsCount);
        }
        finally
        {
            sender.Stop();
            packets.Stop();
            client.CloseAllTransmission();
            server.CloseAllTransmission();
        }
    }

    [Theory]
    [InlineData(10)] // One datagram
    [InlineData(3_000)] // Three datagrams
    [InlineData(300_000)] // A block under flow control
    public async Task SendCompletesWhenThePeerHasAcknowledgedTheBlock(int length)
    {
        this.fixture.NetUnit.Responders.Register(SinkResponder.Instance);
        while (SinkResponder.Lengths.Reader.TryRead(out _))
        {
        }

        using var connection = await this.fixture.NetUnit.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);
        var data = new byte[length];
        Assert.True(NetHelper.TrySerialize(data, out var serialized));
        var serializedLength = serialized.Length;
        serialized.Return();

        Assert.Equal(NetResult.Success, await connection.Send(data, SinkResponder.Id, TestToken).WaitAsync(TransferLimit, TestToken));
        Assert.Equal(0, connection.SendTransmissionsCount);
        Assert.Equal(serializedLength, await SinkResponder.Lengths.Reader.ReadAsync(TestToken).AsTask().WaitAsync(WaitLimit, TestToken));
        Assert.Equal(2, await connection.GetService<IBasicService>().IncrementInt(1).WaitAsync(WaitLimit, TestToken));
    }

    [Fact]
    public async Task AbandonedWaitDoesNotKeepATransmission()
    {
        using var connection = this.CreateConnection(new() { MaxTransmissions = 1, TransmissionTimeout = TimeSpan.FromMilliseconds(200), }, this.CreateConnectionTerminal());
        var waiters = GetField<Queue<TaskCompletionSource<SendTransmission?>>>(connection, "sendTransmissionWaiters");
        var occupied = connection.TryCreateSendTransmission();
        Assert.NotNull(occupied);
        try
        {
            // The time limit passes while the requests wait for the only transmission.
            Assert.Equal(NetResult.NoTransmission, await connection.Send(1, 0, TestToken).WaitAsync(WaitLimit, TestToken));
            Assert.Null((await connection.TryCreateSendTransmission(TimeSpan.FromMilliseconds(100), TestToken).AsTask().WaitAsync(WaitLimit, TestToken)).Transmission);

            // The requests are canceled while they wait.
            connection.Agreement.TransmissionTimeout = TimeSpan.FromSeconds(30);
            using (var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestToken))
            {
                var waiting = connection.TryCreateSendTransmission(TimeSpan.FromSeconds(30), cancellation.Token).AsTask();
                var request = connection.SendAndReceive<int, int>(1, 0, cancellation.Token);
                Assert.False(waiting.IsCompleted);
                Assert.False(request.IsCompleted);
                cancellation.Cancel();
                Assert.Null((await waiting.WaitAsync(WaitLimit, TestToken)).Transmission);
                Assert.Equal(NetResult.Canceled, (await request.WaitAsync(WaitLimit, TestToken)).Result);
            }

            // The released transmission goes to the request that still waits, behind the abandoned ones.
            Assert.NotEmpty(waiters);
            var next = connection.TryCreateSendTransmission(TimeSpan.FromSeconds(30), TestToken).AsTask();
            Assert.False(next.IsCompleted);
            occupied.Dispose();
            occupied = (await next.WaitAsync(WaitLimit, TestToken)).Transmission;
            Assert.NotNull(occupied);
            Assert.Equal(1, connection.SendTransmissionsCount);
            Assert.Empty(waiters);

            // A transmission is assigned in the same moment as the request is canceled: the request gives it back.
            using (var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestToken))
            {
                var waiting = connection.TryCreateSendTransmission(TimeSpan.FromSeconds(30), cancellation.Token).AsTask();
                Assert.False(waiting.IsCompleted);
                Task cancel;
                using (GetField<SendTransmission.GoshujinClass>(connection, "sendTransmissions").LockObject.EnterScope())
                {// The request cannot take the transmission before the lock is released. The lock is not reentrant, so release the transmission as Connection.RemoveTransmission() does, and cancel on another thread.
                    occupied.DisposeTransmission();
                    occupied.Goshujin = null;
                    typeof(Connection).GetMethod("AssignSendTransmissions", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(connection, null);
                    cancel = Task.Run(cancellation.Cancel, TestToken);
                    Assert.True(SpinWait.SpinUntil(() => cancellation.IsCancellationRequested, WaitLimit));
                }

                Assert.Null((await waiting.WaitAsync(WaitLimit, TestToken)).Transmission);
                await cancel.WaitAsync(WaitLimit, TestToken);
            }

            Assert.Equal(0, connection.SendTransmissionsCount);
            Assert.Empty(waiters);
            occupied = connection.TryCreateSendTransmission();
            Assert.NotNull(occupied);
        }
        finally
        {
            occupied?.Dispose();
        }
    }

    [Theory]
    [InlineData(250, true)]
    [InlineData(30_000, false)]
    public async Task StalledStreamWriterClosesTheConnectionAfterTheTransmissionTimeout(int timeoutMilliseconds, bool closes)
    {
        var connections = this.CreateConnectionTerminal();
        var packets = this.CreatePacketTerminal();
        using var connection = this.CreateConnection(new() { MaxStreamLength = 1_000, TransmissionTimeout = TimeSpan.FromMilliseconds(timeoutMilliseconds), }, connections, packets);
        GetField<ClientConnection.GoshujinClass>(connections, "clientConnections").Add(connection); // Only a registered connection changes its state.
        try
        {
            var (result, stream) = connection.SendStream(100);
            Assert.Equal(NetResult.Success, result);
            Assert.Equal(NetResult.Success, await stream!.Send(new byte[1], TestToken));
            Assert.Equal(NetResult.Success, await stream.Send(new byte[1], TestToken));

            // The window of two datagrams is full, and the peer answers neither the datagrams nor the knocks.
            var pending = stream.Send(new byte[1], TestToken);
            if (closes)
            {
                Assert.Equal(NetResult.Closed, await pending.WaitAsync(WaitLimit, TestToken));
                Assert.True(connection.IsClosed);
                Assert.True(stream.SendTransmission.IsDisposed);
                Assert.Equal(NetResult.Closed, await stream.Send(new byte[1], TestToken));
            }
            else
            {
                await Task.Delay(500, TestToken);
                Assert.False(pending.IsCompleted);
                Assert.True(connection.IsOpen);
                Assert.True(PacketTerminalAccess.GetPackets(packets).Length >= 2); // It has knocked again.
                stream.Dispose(true);
                Assert.Equal(NetResult.Closed, await pending.WaitAsync(WaitLimit, TestToken));
            }
        }
        finally
        {
            packets.Stop();
            connection.CloseAllTransmission();
        }
    }

    [Theory]
    [InlineData(Reason.Cancel, NetResult.Canceled)]
    [InlineData(Reason.Close, NetResult.Closed)]
    [InlineData(Reason.Timeout, NetResult.Timeout)]
    public async Task CompletionReportsWhyTheResponseDidNotArrive(Reason reason, NetResult expected)
    {
        using var connection = this.CreateConnection(new() { MaxStreamLength = 1_000, }, this.CreateConnectionTerminal());
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        try
        {
            var (result, stream) = connection.SendStreamAndReceive<int>(1_000);
            Assert.Equal(NetResult.Success, result);
            Assert.Equal(NetResult.Success, await stream!.Send(new byte[1], TestToken));

            // The end of the stream is queued, and the completion waits for the response.
            var completion = stream.CompleteSendAndReceive(cancellation.Token);
            Assert.Equal(NetTransmissionMode.StreamCompleted, stream.SendTransmission.Mode);
            Assert.False(completion.IsCompleted);
            Assert.Equal(1, connection.ReceiveTransmissionsCount);

            if (reason == Reason.Cancel)
            {
                cancellation.Cancel();
            }
            else if (reason == Reason.Close)
            {
                connection.CloseInternal();
            }
            else
            {// The peer has acknowledged the whole stream, but it does not respond as long as the receiver is kept.
                stream.SendTransmission.ProcessReceive_AckBlock(10, 2, Span<byte>.Empty, 0);
                Assert.True(stream.SendTransmission.IsDisposed);
                var stale = Mics.FastSystem - Mics.FromSeconds(30);
                stream.SendTransmission.AckedMics = stale;
                GetField<ReceiveTransmission>(stream, "receiveTransmission").ReceivedOrDisposedMics = stale;
                connection.CleanTransmission();
            }

            Assert.Equal(expected, (await completion.WaitAsync(WaitLimit, TestToken)).Result);
            Assert.Equal(0, connection.ReceiveTransmissionsCount);
        }
        finally
        {
            connection.CloseAllTransmission();
        }
    }

    private static void Deliver(Connection connection, BytePool.RentedMemory datagram)
    {// Decryption is in place, so the connection receives a copy.
        var copy = PacketPool.Rent().AsMemory(0, datagram.Length);
        datagram.Span.CopyTo(copy.Span);
        connection.ProcessReceive(copy);
        copy.Return();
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

    private ClientConnection CreateConnection(ConnectionAgreement agreement, ConnectionTerminal connections, PacketTerminal? packets = null)
    {// Nothing answers at the endpoint.
        var terminal = this.fixture.NetUnit.NetTerminal;
        var connection = new ClientConnection(packets ?? terminal.PacketTerminal, connections, 12345, Alternative.NetNode, new(0, new IPEndPoint(IPAddress.Loopback, 12345)));
        connection.Initialize(agreement, new byte[Connection.EmbryoSize]);
        return connection;
    }

    private ConnectionTerminal CreateConnectionTerminal()
        => new(this.fixture.NetUnit.ServiceProvider, this.fixture.NetUnit.NetTerminal); // No thread processes it: nothing is sent, resent or cleaned.

    private PacketTerminal CreatePacketTerminal()
        => new(this.fixture.NetUnit.NetBase, this.fixture.NetUnit.NetTerminal, this.fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>().RootLogService.GetLogger<PacketTerminal>()); // Collects the priority frames.

    private NetSender CreateSender()
    {// A sender that only queues the datagrams.
        var terminal = this.fixture.NetUnit.NetTerminal;
        var sender = new NetSender(terminal, terminal.NetBase, this.fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>().RootLogService.GetLogger<NetSender>());
        typeof(NetSender).GetMethod("Prepare", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sender, null);
        return sender;
    }

    private sealed class SinkResponder : INetResponder
    {// Receives a block without responding.
        public const ulong Id = 0x5254_4154_0001;

        public static readonly SinkResponder Instance = new();

        public static Channel<int> Lengths { get; } = Channel.CreateUnbounded<int>();

        public ulong DataId => Id;

        public void Respond(TransmissionContext transmissionContext)
        {
            Lengths.Writer.TryWrite(transmissionContext.RentMemory.Length);
            transmissionContext.Return();
        }
    }
}
