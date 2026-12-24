// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Threading.Channels;
using Arc.Crypto;
using Netsphere;
using Netsphere.Core;
using Netsphere.Crypto;

namespace xUnitTest.NetsphereTest;

[NetService]
public interface IOperationReviewService : INetService, INetServiceWithUpdateAgreement, INetServiceWithConnectBidirectionally
{
    Task<NetResultAndValue<int>> Add(int x, int y);

    void AddToChannel(int x, int y, ref ResponseChannel<int> channel);

    Task<SendStream?> Upload(ulong hash, long maxLength);

    Task<SendStreamAndReceive<ulong>?> UploadAndGetHash(long maxLength);

    Task<SendStream?> UploadBlocks(long maxLength);

    Task<SendStream?> UploadMoreBlocks(byte[] first, long maxLength);

    Task<SendStreamAndReceive<int[]>?> UploadAndGetText(long maxLength);

    Task<ReceiveStream?> Download(int length);

    Task<ReceiveStream?> DownloadAndFail(int length);
}

[NetObject]
public class OperationReviewService : IOperationReviewService, INetObject
{
    public const long MaxStreamLength = 10_000_000;

    private static int closedConnections;

    /// <summary>
    /// Gets the results of the uploads on the server side.
    /// </summary>
    public static Channel<NetResult> UploadResults { get; } = Channel.CreateUnbounded<NetResult>();

    /// <summary>
    /// Gets the results of the byte arrays inside the uploads.
    /// </summary>
    public static Channel<(NetResult Result, int Length)> Blocks { get; } = Channel.CreateUnbounded<(NetResult Result, int Length)>();

    /// <summary>
    /// Gets or sets a task that delays the reading of the uploads.
    /// </summary>
    public static Task ReadyToRead { get; set; } = Task.CompletedTask;

    public static int ClosedConnections => Volatile.Read(ref closedConnections);

    public static byte[] CreateData(int length)
    {
        var data = new byte[length];
        new Xoshiro256StarStar((ulong)length).NextBytes(data);
        return data;
    }

    public Task<NetResultAndValue<int>> Add(int x, int y) => Task.FromResult(new NetResultAndValue<int>(x + y));

    public void AddToChannel(int x, int y, ref ResponseChannel<int> channel) => channel.SetResponse(x + y);

    public async Task<SendStream?> Upload(ulong hash, long maxLength)
    {
        var context = TransmissionContext.Current;
        using var destination = new MemoryStream();
        await ReadyToRead;
        var result = await NetHelper.ReceiveStreamToStream(context.GetReceiveStream(), destination);
        UploadResults.Writer.TryWrite(result);
        if (result == NetResult.Success && FarmHash.Hash64(destination.ToArray()) != hash)
        {
            result = NetResult.InvalidData;
        }

        context.Result = result;
        return default;
    }

    public async Task<SendStreamAndReceive<ulong>?> UploadAndGetHash(long maxLength)
    {
        var stream = TransmissionContext.Current.GetReceiveStream<ulong>();
        using var destination = new MemoryStream();
        await ReadyToRead;
        var result = await NetHelper.ReceiveStreamToStream(stream, destination);
        UploadResults.Writer.TryWrite(result);
        if (result == NetResult.Success)
        {
            stream.SendAndDispose(FarmHash.Hash64(destination.ToArray()));
        }

        return default;
    }

    public async Task<SendStream?> UploadBlocks(long maxLength)
    {
        var stream = (IReceiveStreamInternal)TransmissionContext.Current.GetReceiveStream();
        NetResultAndValue<byte[]> r;
        do
        {
            r = await stream.ReceiveBlock<byte[]>();
            Blocks.Writer.TryWrite((r.Result, r.Value?.Length ?? 0));
        }
        while (r.Result == NetResult.Success);

        return default;
    }

    public Task<SendStream?> UploadMoreBlocks(byte[] first, long maxLength)
    {
        Blocks.Writer.TryWrite((NetResult.Success, first.Length));
        return this.UploadBlocks(maxLength);
    }

    public async Task<SendStreamAndReceive<int[]>?> UploadAndGetText(long maxLength)
    {// Responds with another type.
        var stream = TransmissionContext.Current.GetReceiveStream<string>();
        await NetHelper.ReceiveStreamToStream(stream, Stream.Null);
        stream.SendAndDispose("text");
        return default;
    }

    public async Task<ReceiveStream?> Download(int length)
    {
        var (_, stream) = TransmissionContext.Current.GetSendStream(length);
        if (stream is not null)
        {
            await NetHelper.StreamToSendStream(new MemoryStream(CreateData(length)), stream);
        }

        return default;
    }

    public async Task<ReceiveStream?> DownloadAndFail(int length)
    {// Announces twice as much as it sends.
        var (_, stream) = TransmissionContext.Current.GetSendStream(length * 2);
        if (stream is not null)
        {
            await stream.Send(CreateData(length));
        }

        throw new InvalidOperationException();
    }

    public Task<NetResult> UpdateAgreement(CertificateToken<ConnectionAgreement> token)
        => Task.FromResult(TransmissionContext.Current.ServerConnection.ValidateAndVerifyWithSalt(token) && token.Target.MaxStreamLength <= MaxStreamLength ? NetResult.Success : NetResult.Refused);

    /// <summary>
    /// Accepts signed tokens only, and calls the service of the client before it answers.
    /// </summary>
    /// <param name="token">The agreement signed by the client.</param>
    /// <returns>The result of the call.</returns>
    public async Task<NetResult> ConnectBidirectionally(CertificateToken<ConnectionAgreement>? token)
    {
        var connection = TransmissionContext.Current.ServerConnection;
        if (token is null || !connection.ValidateAndVerifyWithSalt(token))
        {
            return NetResult.NotAuthenticated;
        }

        var result = await connection.PrepareBidirectionalConnection().GetService<IOperationReviewService>().Add(10, 20);
        return result.Result == NetResult.Success && result.Value != 30 ? NetResult.InvalidData : result.Result;
    }

    public void OnConnectionClosed() => Interlocked.Increment(ref closedConnections);
}
