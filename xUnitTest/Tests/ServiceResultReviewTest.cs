// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere;
using Xunit;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// Covers the results that the client receives when a service method returns no value, or when a filter does not call the method.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class ServiceResultReviewTest
{
    private readonly NetFixture fixture;

    public ServiceResultReviewTest(NetFixture fixture)
    {
        this.fixture = fixture;
        this.fixture.NetUnit.Services.EnableNetService<IServiceResultReviewService>();
        this.fixture.NetUnit.Services.EnableNetService<IRejectedReviewService>();
    }

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ResultIsReportedWithoutAValue()
    {
        using var connection = await this.Connect();
        var service = connection.GetService<IServiceResultReviewService>();

        Assert.Equal(new(NetResult.NotFound), await service.FindText(2));
        Assert.Equal(new(NetResult.Success), await service.FindText(0));
        Assert.Equal(new("text"), await service.FindText(1));

        Assert.Equal(new(NetResult.NotFound), await service.FindData(2));
        Assert.Equal(new(NetResult.Success), await service.FindData(0));
        Assert.Equal([1, 2, 3], (await service.FindData(1)).Value);

        Assert.Equal(new(NetResult.NotFound), await service.FindNumber(2));
        Assert.Equal(new(NetResult.Success), await service.FindNumber(0));
        Assert.Equal(new((int?)10), await service.FindNumber(1));

        // The value of a failure is transferred, too.
        Assert.Equal(new(NetResult.InvalidData, "reason"), await service.FailWithValue("reason"));
    }

    [Fact]
    public async Task ResponseOfAnUploadCanBeNull()
    {
        using var connection = await this.Connect();
        var stream = await connection.GetService<IServiceResultReviewService>().UploadAndGetNull(10);
        Assert.NotNull(stream);
        Assert.Equal(NetResult.Success, await stream.Send(new byte[10], TestToken));
        Assert.Equal(new(NetResult.Success), await stream.CompleteSendAndReceive(TestToken));
    }

    [Theory]
    [InlineData(0)] // Serialized as one byte, which is also the form of NetResult.Success.
    [InlineData(5)]
    [InlineData(1_000_000)]
    public async Task RejectedCallDoesNotReturnTheRequest(int x)
    {
        using var connection = await this.Connect();
        var service = connection.GetService<IRejectedReviewService>();
        var executed = RejectedReviewService.Executed;

        await service.Execute(x);
        Assert.Equal(NetResult.NotAuthenticated, await service.GetResult(x));
        Assert.Equal(0, await service.GetNumber(x));
        Assert.Equal(new(NetResult.NotAuthenticated), await service.GetResultAndNumber(x));
        Assert.Equal(new(NetResult.NotAuthenticated), await service.GetResultAndText(x));
        Assert.Null(await service.GetData(new byte[Math.Min(x + 1, 10_000)]));
        Assert.Null(await service.Download(x));

        var completion = new TaskCompletionSource<(NetResult Result, int Value)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var channel = new ResponseChannel<int>((result, value) => completion.TrySetResult((result, value)));
        service.GetByChannel(x, ref channel);
        Assert.Equal((NetResult.NotAuthenticated, 0), await completion.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken));

        foreach (var delay in new[] { 0, 100, })
        {// The client can also learn of the rejection before it completes the stream.
            var upload = await service.Upload(x, 10);
            Assert.NotNull(upload);
            await Task.Delay(delay, TestToken);
            Assert.Equal(NetResult.NotAuthenticated, await upload.Complete(TestToken));
        }

        Assert.Equal(executed, RejectedReviewService.Executed);
    }

    private async Task<ClientConnection> Connect()
    {
        var connection = await this.fixture.NetUnit.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);
        return connection;
    }
}
