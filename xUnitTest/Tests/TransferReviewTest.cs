// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Net;
using System.Runtime.InteropServices;
using Netsphere;
using Netsphere.Core;
using Netsphere.Crypto;
using Netsphere.Internal;
using Netsphere.Responder;
using Xunit;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// Covers requests that fail, blocks inside streams, and calls from the server to the client.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class TransferReviewTest
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);

    private readonly NetFixture fixture;

    public TransferReviewTest(NetFixture fixture) => this.fixture = fixture;

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RequestsWithoutAnswerTimeOut()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        using var connection = new ClientConnection(terminal.PacketTerminal, terminal.ConnectionTerminal, 12345, Alternative.NetNode, new(0, new IPEndPoint(IPAddress.Loopback, 12345)));
        connection.Initialize(new() { TransmissionTimeout = TimeSpan.FromMilliseconds(200), MaxTransmissions = 10, }, new byte[Connection.EmbryoSize]);
        Assert.True(NetHelper.TrySerialize(1, out var memory));
        try
        {
            var send = connection.Send(1, 0, TestToken);
            var sendAndReceive = connection.SendAndReceive<int, int>(1, 0, TestToken);
            var receiveStream = connection.SendAndReceiveStream(1, 0, TestToken);
            var rpc = ((IClientConnectionInternal)connection).RpcSendAndReceive(memory, 1, TestToken);
            var rpcStream = ((IClientConnectionInternal)connection).RpcSendAndReceiveStream(memory, 1, TestToken);
            Assert.Equal(NetResult.Timeout, await send.WaitAsync(WaitLimit, TestToken));
            Assert.Equal(NetResult.Timeout, (await sendAndReceive.WaitAsync(WaitLimit, TestToken)).Result);
            Assert.Equal((NetResult.Timeout, null), await receiveStream.WaitAsync(WaitLimit, TestToken));
            Assert.Equal(NetResult.Timeout, (await rpc.WaitAsync(WaitLimit, TestToken)).Result);
            Assert.Equal((NetResult.Timeout, null), await rpcStream.WaitAsync(WaitLimit, TestToken));

            // The transmissions are released.
            Assert.True(connection.IsActive);
            Assert.Equal(0, connection.SendTransmissionsCount);
        }
        finally
        {
            memory.Return();
        }
    }

    [Fact]
    public async Task InvalidRequestsAndResponsesAreReported()
    {
        var responders = this.fixture.NetUnit.Responders;
        responders.Register(MemoryResponder.Instance);
        responders.Register(TestStreamResponder.Instance);
        responders.Register(new SumResponder());
        responders.Register(new TextResponder());
        using var connection = await this.Connect();

        // The server cannot read the request.
        Assert.Equal(NetResult.DeserializationFailed, (await connection.SendAndReceive<string, int>("x", MemoryResponder.Instance.DataId, TestToken)).Result);
        Assert.Equal(NetResult.DeserializationFailed, (await connection.SendAndReceive<string, int>("x", new SumResponder().DataId, TestToken)).Result);
        Assert.Equal((NetResult.DeserializationFailed, null), await connection.SendAndReceiveStream("x", TestStreamResponder.Instance.DataId, TestToken));
        Assert.Equal(6, (await connection.SendAndReceive<int[], int>([1, 2, 3], 0, TestToken)).Value);

        // The client cannot read the response.
        Assert.Equal(NetResult.DeserializationFailed, (await connection.SendAndReceive<int, int[]>(1, TextResponder.Id, TestToken)).Result);
        Assert.Equal("text", (await connection.SendAndReceive<int, string>(1, TextResponder.Id, TestToken)).Value);
        this.fixture.NetUnit.Services.EnableNetService<IOperationReviewService>();
        using var connection2 = await this.Connect();
        var stream = await connection2.GetService<IOperationReviewService>().UploadAndGetText(100);
        Assert.NotNull(stream);
        Assert.Equal(NetResult.Success, await stream.Send(new byte[100], TestToken));
        Assert.Equal(NetResult.DeserializationFailed, (await stream.CompleteSendAndReceive(TestToken)).Result);
    }

    [Theory]
    [InlineData(10)]
    [InlineData(200_000)] // Larger than the initial buffer
    public async Task BlocksAndBytesShareAStream(int length)
    {
        this.fixture.NetUnit.Services.EnableNetService<IOperationReviewService>();
        using var connection = await this.Connect();
        var data = OperationReviewService.CreateData(length);
        var stream = await connection.GetService<IOperationReviewService>().UploadMoreBlocks(data, 1_000_000);
        Assert.NotNull(stream);
        Assert.Equal(NetResult.Success, await stream.SendBlock(data.AsMemory(1).ToArray(), TestToken));
        Assert.Equal(NetResult.SerializationFailed, await stream.SendBlock(this, TestToken));
        Assert.Equal(NetResult.Success, await stream.SendBlock(Array.Empty<byte>(), TestToken));
        Assert.Equal(NetResult.Success, await stream.Complete(TestToken));
        Assert.Equal((NetResult.Success, length), await NextBlock());
        Assert.Equal((NetResult.Success, length - 1), await NextBlock());
        Assert.Equal((NetResult.Success, 0), await NextBlock());
        Assert.Equal((NetResult.Completed, 0), await NextBlock());
    }

    [Fact]
    public async Task InvalidBlocksInAStreamAreRejected()
    {
        this.fixture.NetUnit.Services.EnableNetService<IOperationReviewService>();
        using var connection = await this.Connect();
        var service = connection.GetService<IOperationReviewService>();

        await Send([10, 0], NetResult.DeserializationFailed); // Incomplete length
        await Send([10, 0, 0, 0, 1, 2], NetResult.DeserializationFailed); // Incomplete block
        await Send([255, 255, 255, 255, 1, 2], NetResult.DeserializationFailed); // Negative length
        await Send([2, 0, 0, 0, 1, 2], NetResult.DeserializationFailed); // Not a byte array
        await Send([232, 3, 0, 0, 1], NetResult.DeserializationFailed); // Longer than the stream
        await Send([.. BitConverter.GetBytes(NetFixture.MaxBlockSize + 1), 1], NetResult.BlockSizeLimit);
        await Send([], NetResult.Completed);
        Assert.Equal(3, (await service.Add(1, 2)).Value);

        async Task Send(byte[] data, NetResult expected)
        {
            var stream = await service.UploadBlocks(1_000);
            Assert.NotNull(stream);
            await stream.Send(data, TestToken);
            await stream.Complete(TestToken);
            Assert.Equal((expected, 0), await NextBlock());
        }
    }

    [Fact]
    public async Task ConnectingBidirectionallyEnablesCallsFromTheServer()
    {
        this.fixture.NetUnit.Services.EnableNetService<IOperationReviewService>();
        using var connection = await this.Connect();
        var service = connection.GetService<IOperationReviewService>();
        Assert.False(connection.Agreement.EnableBidirectionalConnection);

        // Refused
        Assert.Equal(NetResult.NotAuthenticated, await service.ConnectBidirectionally(null));
        Assert.False(connection.Agreement.EnableBidirectionalConnection);

        // The client does not provide the service.
        using var seedKey = SeedKey.NewSignature();
        var token = new CertificateToken<ConnectionAgreement>(connection.Agreement with { MaxStreamLength = OperationReviewService.MaxStreamLength, });
        connection.SignWithSalt(token, seedKey);
        Assert.Equal(NetResult.NoNetService, await service.ConnectBidirectionally(token));
        Assert.False(connection.Agreement.EnableBidirectionalConnection);

        var server = connection.PrepareBidirectionalConnection();
        Assert.True(server.GetContext().EnableNetService<IOperationReviewService>());
        Assert.Equal(NetResult.Success, await service.ConnectBidirectionally(token));
        Assert.True(connection.Agreement.EnableBidirectionalConnection);
        Assert.Equal(OperationReviewService.MaxStreamLength, connection.Agreement.MaxStreamLength);
        Assert.Same(server, connection.PrepareBidirectionalConnection());

        connection.CloseInternal();
        Assert.Equal(NetResult.Closed, await service.ConnectBidirectionally(token));
        Assert.Throws<ObjectDisposedException>(connection.PrepareBidirectionalConnection);
    }

    [Fact]
    public async Task RangesAcknowledgeTheDatagramsOfASmallRequest()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        using var connection = new ClientConnection(terminal.PacketTerminal, terminal.ConnectionTerminal, 12345, Alternative.NetNode, new(0, new IPEndPoint(IPAddress.Loopback, 12345)));
        connection.Initialize(new() { MaxTransmissions = 10, }, new byte[Connection.EmbryoSize]);
        foreach (var ranges in new int[][]
        {
            [1, 3], // 0 is acknowledged by the successive position.
            [2, 3, 1, 2],
            [1, 2, 2, 3, 0, 1],
        })
        {
            using var transmission = connection.TryCreateSendTransmission();
            Assert.NotNull(transmission);
            Assert.True(NetHelper.TrySerialize(new byte[3_000], out var memory));
            var completion = new TaskCompletionSource<NetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.Equal(NetResult.Success, transmission.SendBlock(0, 1, memory, completion));
            memory.Return();
            Assert.Equal(3, transmission.GeneSerialMax);

            // Ranges outside the request are ignored.
            foreach (var invalid in new int[][] { [-1, 3], [0, 4], [3, 4], [2, 2], [2, 1], [int.MinValue, int.MaxValue], })
            {
                Acknowledge(transmission, 0, invalid);
                Assert.False(completion.Task.IsCompleted);
                Assert.Equal(NetTransmissionMode.Burst, transmission.Mode);
            }

            Acknowledge(transmission, 1, []);
            Assert.False(completion.Task.IsCompleted);
            Acknowledge(transmission, 0, ranges);
            Assert.Equal(NetResult.Success, await completion.Task.WaitAsync(WaitLimit, TestToken));
            Assert.Equal(NetTransmissionMode.Disposed, transmission.Mode);
        }

        Assert.Equal(0, connection.SendTransmissionsCount);

        static void Acknowledge(SendTransmission transmission, int successive, int[] ranges)
            => transmission.ProcessReceive_AckBlock(3, successive, MemoryMarshal.AsBytes(ranges.AsSpan()), (ushort)(ranges.Length / 2));
    }

    private static async Task<(NetResult Result, int Length)> NextBlock()
        => await OperationReviewService.Blocks.Reader.ReadAsync(TestToken).AsTask().WaitAsync(WaitLimit, TestToken);

    private async Task<ClientConnection> Connect()
    {
        var connection = await this.fixture.NetUnit.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);
        return connection;
    }

    private sealed class SumResponder : AsyncResponder<int[], int>
    {
        public override NetResultAndValue<int> RespondAsync(int[] value) => new(value.Sum());
    }

    private sealed class TextResponder : INetResponder
    {
        public const ulong Id = 0x5443_5253_0001;

        public ulong DataId => Id;

        public void Respond(TransmissionContext transmissionContext)
        {
            transmissionContext.Return();
            transmissionContext.SendAndForget("text", Id);
        }
    }
}
