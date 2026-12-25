// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Threading.Channels;
using Netsphere;
using Tinyhand;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// Service methods with a single argument that the generated code or the stream of an upload has to transfer in a special form:
/// a result, raw bytes, or a value that can be <see langword="null"/>.
/// </summary>
[NetService]
public interface IServiceGeneratorFixService : INetService
{
    Task<NetResult> EchoResult(NetResult result);

    Task<NetResult> EchoResultWithToken(NetResult result, CancellationToken cancellationToken);

    /// <summary>
    /// Sends the result back as the data id of a stream and as its only byte.
    /// </summary>
    /// <param name="result">The result.</param>
    /// <returns>The stream.</returns>
    Task<ReceiveStream?> DownloadResult(NetResult result);

    Task<NetResultAndValue<int>> CountArray(byte[] data);

    Task<NetResultAndValue<int>> CountMemory(ReadOnlyMemory<byte> data);

    Task<byte[]?> EchoArray(byte[] data);

    Task<Memory<byte>> EchoMemory(Memory<byte> data);

    Task<ReadOnlyMemory<byte>> EchoReadOnlyMemory(ReadOnlyMemory<byte> data, CancellationToken cancellationToken);

    Task<SendStream?> UploadNamed(string? name, long maxLength);

    Task<SendStream?> UploadRequired(string name, long maxLength);

    /// <summary>
    /// Responds with the option, or with -1 if it is <see langword="null"/>.
    /// </summary>
    /// <param name="option">The option.</param>
    /// <param name="maxLength">The maximum length of the stream.</param>
    /// <returns>The stream.</returns>
    Task<SendStreamAndReceive<int>?> UploadOption(int? option, long maxLength);

    /// <summary>
    /// Reads the stream and responds with a value that cannot be serialized.
    /// </summary>
    /// <param name="maxLength">The maximum length of the stream.</param>
    /// <returns>The stream.</returns>
    Task<SendStreamAndReceive<UnserializableResponse>?> UploadAndFail(long maxLength);
}

[NetObject]
public class ServiceGeneratorFixService : IServiceGeneratorFixService
{
    /// <summary>
    /// Gets the uploads that reached a service method: the name argument and the number of bytes read from the stream.
    /// </summary>
    public static Channel<(string? Name, long Length)> Uploads { get; } = Channel.CreateUnbounded<(string? Name, long Length)>();

    public Task<NetResult> EchoResult(NetResult result) => Task.FromResult(result);

    public Task<NetResult> EchoResultWithToken(NetResult result, CancellationToken cancellationToken) => Task.FromResult(result);

    public async Task<ReceiveStream?> DownloadResult(NetResult result)
    {
        var (_, stream) = TransmissionContext.Current.GetSendStream(1, (ulong)result);
        if (stream is not null)
        {
            await stream.Send(new[] { (byte)result, });
            await stream.Complete();
        }

        return default;
    }

    public Task<NetResultAndValue<int>> CountArray(byte[] data) => Task.FromResult(new NetResultAndValue<int>(data.Length));

    public Task<NetResultAndValue<int>> CountMemory(ReadOnlyMemory<byte> data) => Task.FromResult(new NetResultAndValue<int>(data.Length));

    public Task<byte[]?> EchoArray(byte[] data) => Task.FromResult<byte[]?>(data);

    public Task<Memory<byte>> EchoMemory(Memory<byte> data) => Task.FromResult(data);

    public Task<ReadOnlyMemory<byte>> EchoReadOnlyMemory(ReadOnlyMemory<byte> data, CancellationToken cancellationToken) => Task.FromResult(data);

    public Task<SendStream?> UploadNamed(string? name, long maxLength) => ReadUpload(name);

    public Task<SendStream?> UploadRequired(string name, long maxLength) => ReadUpload(name);

    public async Task<SendStreamAndReceive<int>?> UploadOption(int? option, long maxLength)
    {
        var stream = TransmissionContext.Current.GetReceiveStream<int>();
        if (await NetHelper.ReceiveStreamToStream(stream, Stream.Null) == NetResult.Success)
        {
            stream.SendAndDispose(option ?? -1);
        }

        return default;
    }

    public async Task<SendStreamAndReceive<UnserializableResponse>?> UploadAndFail(long maxLength)
    {
        var stream = TransmissionContext.Current.GetReceiveStream<UnserializableResponse>();
        if (await NetHelper.ReceiveStreamToStream(stream, Stream.Null) == NetResult.Success)
        {
            stream.SendAndDispose(new()); // The result is not checked, as in the example of the README.
        }

        return default;
    }

    private static async Task<SendStream?> ReadUpload(string? name)
    {
        var context = TransmissionContext.Current;
        using var destination = new MemoryStream();
        var result = await NetHelper.ReceiveStreamToStream(context.GetReceiveStream(), destination);
        Uploads.Writer.TryWrite((name, destination.Length));
        context.Result = result;
        return default;
    }
}

/// <summary>
/// A response whose serialization fails.
/// </summary>
[TinyhandObject]
public partial class UnserializableResponse
{
    [Key(0)]
    public int Value
    {
        get => throw new InvalidOperationException("Expected serialization failure.");
        set { }
    }
}
