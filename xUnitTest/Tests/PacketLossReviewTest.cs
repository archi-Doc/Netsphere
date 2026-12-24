// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Arc.Crypto;
using Netsphere;
using Netsphere.Packet;
using Xunit;

namespace xUnitTest.NetsphereTest;

[Collection(NetFixtureCollection.Name)]
public class PacketLossReviewTest : IDisposable
{// The delivery failure ratio is effective only in debug builds. In release builds, these tests run without a loss.
    private readonly NetFixture fixture;

    public PacketLossReviewTest(NetFixture fixture)
    {
        this.fixture = fixture;
        this.fixture.NetUnit.Responders.Register(Netsphere.Responder.MemoryResponder.Instance);
    }

    public void Dispose()
        => this.SetDeliveryFailureRatio(0);

    [Theory]
    [InlineData(0.02)]
    [InlineData(0.15)]
    public async Task TransfersSurvivePacketLoss(double ratio)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var connection = await this.fixture.NetUnit.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);
        this.SetDeliveryFailureRatio(ratio);

        // Small requests at the same time.
        var basicService = connection.GetService<IBasicService>();
        var results = await Task.WhenAll(Enumerable.Range(0, 30).Select(x => basicService.IncrementInt(x))).WaitAsync(timeout.Token);
        Assert.Equal(Enumerable.Range(1, 30), results);

        // Blocks in both directions.
        foreach (var length in new[] { 10_000, 300_000, })
        {
            var block = CreateData(length);
            var response = await connection.SendAndReceive<Memory<byte>, Memory<byte>>(block, 0, timeout.Token);
            Assert.Equal(NetResult.Success, response.Result);
            Assert.True(block.AsSpan().SequenceEqual(response.Value.Span));
        }

        await TransferStreams(connection, 500_000, timeout.Token);
    }

    [Fact]
    public async Task TransfersResumeAfterAnInterruption()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var connection = await this.fixture.NetUnit.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);
        await TransferStreams(connection, 100_000, timeout.Token);

        // Nothing is delivered for a while.
        this.SetDeliveryFailureRatio(1);
        var request = connection.GetService<IBasicService>().IncrementInt(1);
        var transfer = TransferStreams(connection, 1_000_000, timeout.Token);
        await Task.Delay(400, timeout.Token);
#if DEBUG
        Assert.False(request.IsCompleted);
        Assert.False(transfer.IsCompleted);
#endif

        this.SetDeliveryFailureRatio(0);
        Assert.Equal(2, await request.WaitAsync(timeout.Token));
        await transfer;
        Assert.True(connection.IsOpen);
    }

    [Fact]
    public async Task LostHandshakesAndPacketsAreRepeated()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var packetTerminal = terminal.PacketTerminal;
        var (timeoutMics, resendCount) = (packetTerminal.RetransmissionTimeoutMics, packetTerminal.MaxResendCount);
        packetTerminal.RetransmissionTimeoutMics = 20_000;
        packetTerminal.MaxResendCount = 50;
        this.SetDeliveryFailureRatio(0.5);
        try
        {
            using var connection = await terminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
            Assert.NotNull(connection);
            for (var i = 0; i < 5; i++)
            {
                var ping = await packetTerminal.SendAndReceive<PingPacket, PingPacketResponse>(Alternative.NetAddress, new("ping"), 0, TestContext.Current.CancellationToken);
                Assert.Equal(NetResult.Success, ping.Result);
                Assert.Equal("Test", ping.Value!.Message);
            }

            this.SetDeliveryFailureRatio(0);
            Assert.Equal(1, await connection.GetService<IBasicService>().IncrementInt(0));
        }
        finally
        {
            packetTerminal.RetransmissionTimeoutMics = timeoutMics;
            packetTerminal.MaxResendCount = resendCount;
        }
    }

    private static byte[] CreateData(int length)
    {
        var data = new byte[length];
        new Xoshiro256StarStar((ulong)length).NextBytes(data);
        return data;
    }

    private static async Task TransferStreams(ClientConnection connection, int length, CancellationToken cancellationToken)
    {
        var data = CreateData(length);
        var service = connection.GetService<IStreamService>();
        var upload = await service.PutAndGetHash(length);
        Assert.NotNull(upload);
        Assert.Equal(NetResult.Success, await upload.Send(data, cancellationToken));
        var hash = await upload.CompleteSendAndReceive(cancellationToken);
        Assert.Equal(NetResult.Success, hash.Result);
        Assert.Equal(XxHash3.Hash64(data), hash.Value);

        var download = await service.Get("test", length);
        Assert.NotNull(download);
        var buffer = new byte[length];
        var received = await download.Receive(buffer, cancellationToken);
        Assert.Equal(length, received.Written);
        Assert.True(buffer.AsSpan().SequenceEqual(data));
        if (received.Result != NetResult.Completed)
        {
            Assert.Equal(NetResult.Completed, (await download.Receive(new byte[1], cancellationToken)).Result);
        }
    }

    private void SetDeliveryFailureRatio(double ratio)
    {
        this.fixture.NetUnit.NetTerminal.SetDeliveryFailureRatioForTest(ratio);
        this.fixture.NetUnit.Alternative!.SetDeliveryFailureRatioForTest(ratio);
    }
}
