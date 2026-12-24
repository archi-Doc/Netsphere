// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere;

namespace xUnitTest.NetsphereTest;

[NetService]
public interface IServiceResultReviewService : INetService
{
    /// <summary>
    /// Returns a text for 1, a success without a value for 0, and <see cref="NetResult.NotFound"/> for other ids.
    /// </summary>
    /// <param name="id">The id.</param>
    /// <returns>The result and the value.</returns>
    Task<NetResultAndValue<string?>> FindText(int id);

    Task<NetResultAndValue<byte[]?>> FindData(int id);

    Task<NetResultAndValue<int?>> FindNumber(int id);

    Task<NetResultAndValue<string>> FailWithValue(string value);

    Task<SendStreamAndReceive<string?>?> UploadAndGetNull(long maxLength);
}

/// <summary>
/// The methods are never executed, because a filter rejects the calls.
/// </summary>
[NetService]
public interface IRejectedReviewService : INetService
{
    Task Execute(int x);

    Task<NetResult> GetResult(int x);

    Task<int> GetNumber(int x);

    Task<NetResultAndValue<int>> GetResultAndNumber(int x);

    Task<NetResultAndValue<string?>> GetResultAndText(int x);

    Task<byte[]?> GetData(byte[] x);

    void GetByChannel(int x, ref ResponseChannel<int> channel);

    Task<ReceiveStream?> Download(int x);

    Task<SendStream?> Upload(int x, long maxLength);
}

[NetObject]
public class ServiceResultReviewService : IServiceResultReviewService
{
    public async Task<NetResultAndValue<string?>> FindText(int id) => Find(id, "text");

    public async Task<NetResultAndValue<byte[]?>> FindData(int id) => Find(id, new byte[] { 1, 2, 3, });

    public async Task<NetResultAndValue<int?>> FindNumber(int id) => id switch
    {
        0 => new(NetResult.Success),
        1 => new((int?)10),
        _ => new(NetResult.NotFound),
    };

    public async Task<NetResultAndValue<string>> FailWithValue(string value) => new(NetResult.InvalidData, value);

    public async Task<SendStreamAndReceive<string?>?> UploadAndGetNull(long maxLength)
    {
        var stream = TransmissionContext.Current.GetReceiveStream<string?>();
        if (await NetHelper.ReceiveStreamToStream(stream, Stream.Null) == NetResult.Success)
        {
            stream.SendAndDispose(null);
        }

        return default;
    }

    private static NetResultAndValue<T?> Find<T>(int id, T value)
        where T : class
        => id switch
        {
            0 => new(NetResult.Success),
            1 => new(value),
            _ => new(NetResult.NotFound),
        };
}

public class RejectFilter : IServiceFilter
{
    public Task Invoke(TransmissionContext context, Func<TransmissionContext, Task> invoker)
    {
        context.Result = NetResult.NotAuthenticated;
        return Task.CompletedTask;
    }
}

[NetObject]
[NetServiceFilter<RejectFilter>]
public class RejectedReviewService : IRejectedReviewService
{
    private static int executed;

    public static int Executed => Volatile.Read(ref executed);

    public Task Execute(int x) => this.Run(x);

    public Task<NetResult> GetResult(int x) => this.Run(NetResult.Success);

    public Task<int> GetNumber(int x) => this.Run(x);

    public Task<NetResultAndValue<int>> GetResultAndNumber(int x) => this.Run(new NetResultAndValue<int>(x));

    public Task<NetResultAndValue<string?>> GetResultAndText(int x) => this.Run(new NetResultAndValue<string?>("text"));

    public Task<byte[]?> GetData(byte[] x) => this.Run<byte[]?>(x);

    public void GetByChannel(int x, ref ResponseChannel<int> channel)
    {
        Interlocked.Increment(ref executed);
        channel.SetResponse(x);
    }

    public Task<ReceiveStream?> Download(int x) => this.Run<ReceiveStream?>(default);

    public Task<SendStream?> Upload(int x, long maxLength) => this.Run<SendStream?>(default);

    private Task<T> Run<T>(T value)
    {
        Interlocked.Increment(ref executed);
        return Task.FromResult(value);
    }
}
