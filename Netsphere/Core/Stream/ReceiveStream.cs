// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using Netsphere.Core;

namespace Netsphere;

#pragma warning disable SA1202 // Elements should be ordered by access

/// <summary>
/// Exposes length-prefixed block reception for transport helpers.
/// </summary>
public interface IReceiveStreamInternal
{
    /// <summary>
    /// Receives a block sent by <see cref="SendStreamBase.SendBlock{TSend}(TSend, CancellationToken)"/>.
    /// </summary>
    /// <typeparam name="TReceive">The type of the block.</typeparam>
    /// <param name="cancellationToken">Cancels the read and abandons the stream.</param>
    /// <returns>The result and the block, which is <see langword="null"/> with <see cref="NetResult.Success"/> if the sender sent <see langword="null"/>. <see cref="NetResult.Completed"/> without a value means that the stream ended.</returns>
    Task<NetResultAndValue<TReceive>> ReceiveBlock<TReceive>(CancellationToken cancellationToken = default);
}

/// <summary>
/// Receives a stream in a service method that returns <see cref="SendStreamAndReceive{TReceive}"/>, and sends the response with <see cref="SendAndDispose"/>.
/// </summary>
/// <typeparam name="TResponse">The type of the response.</typeparam>
public readonly struct ReceiveStream<TResponse>
{
    internal ReceiveStream(TransmissionContext transmissionContext, ReceiveStream receiveStream)
    {
        this.transmissionContext = transmissionContext;
        this.receiveStream = receiveStream;
    }

    /// <summary>
    /// Gets the id of the service method.
    /// </summary>
    public ulong DataId => this.receiveStream.DataId;

    /// <summary>
    /// Gets the maximum number of bytes declared by the client.
    /// </summary>
    public long MaxStreamLength => this.receiveStream.MaxStreamLength;

    /// <summary>
    /// Gets the number of bytes read so far.
    /// </summary>
    public long ReceivedLength => this.receiveStream.ReceivedLength;

    internal ReceiveStream BaseStream => this.receiveStream;

    private readonly TransmissionContext transmissionContext;
    private readonly ReceiveStream receiveStream;

    /// <summary>
    /// Reads the next bytes of the stream. See <see cref="ReceiveStream.Receive(Memory{byte}, CancellationToken)"/>.
    /// </summary>
    /// <param name="buffer">The destination, which must remain available until the task completes.</param>
    /// <param name="cancellationToken">Cancels the read and abandons the stream.</param>
    /// <returns>The result and the number of bytes written to the buffer. Bytes returned together with <see cref="NetResult.Completed"/> are the last ones.</returns>
    public Task<(NetResult Result, int Written)> Receive(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => this.receiveStream.Receive(buffer, cancellationToken);

    /// <summary>
    /// Sends the response after the whole stream has been read.
    /// </summary>
    /// <param name="data">The response. If it is <see langword="null"/>, the client receives <see cref="NetResult.Success"/> without a value.</param>
    /// <returns><see cref="NetResult.Success"/> if sending has started, <see cref="NetResult.InvalidOperation"/> if the end of the stream has not been read yet, or another error. A response that cannot be serialized or exceeds the block size limit is reported to the client as <see cref="NetResult.SerializationFailed"/> or <see cref="NetResult.BlockSizeLimit"/>.</returns>
    public NetResult SendAndDispose(TResponse data)
    {
        if (this.receiveStream.ReceiveTransmission.Mode != NetTransmissionMode.Disposed)
        {
            return NetResult.InvalidOperation;
        }

        var result = this.transmissionContext.SendAndForget(data, this.transmissionContext.DataId);
        this.receiveStream.Dispose();
        return result;
    }
}

/// <summary>
/// Receives a stream. A client gets it from a service method, and a server from <see cref="TransmissionContext.GetReceiveStream()"/>.
/// </summary>
/// <remarks>
/// Read until the result is <see cref="NetResult.Completed"/>. Any other result than <see cref="NetResult.Success"/> means that the stream is incomplete.<br/>
/// Await each read. To abandon the stream, cancel a read.
/// </remarks>
/// <example>
/// <code>
/// var stream = await service.Download("name"); // Task&lt;ReceiveStream?&gt; Download(string name)
/// if (stream is not null)
/// {
///     var buffer = new byte[65536];
///     NetResult result;
///     do
///     {
///         (result, var written) = await stream.Receive(buffer);
///         file.Write(buffer, 0, written); // The last bytes arrive together with Completed.
///     }
///     while (result == NetResult.Success);
///
///     var isComplete = result == NetResult.Completed;
/// }
/// </code>
/// </example>
public class ReceiveStream : IReceiveStreamInternal // , IDisposable
{
    internal ReceiveStream(ReceiveTransmission receiveTransmission, ulong dataId, long maxStreamLength)
    {
        this.ReceiveTransmission = receiveTransmission;
        this.DataId = dataId;
        this.MaxStreamLength = maxStreamLength;
    }

    #region FieldAndProperty

    internal ReceiveTransmission ReceiveTransmission { get; }

    /// <summary>
    /// Gets the id of the service method on the server side, or the value passed to <see cref="TransmissionContext.GetSendStream(long, ulong)"/> on the client side.
    /// </summary>
    public ulong DataId { get; }

    /// <summary>
    /// Gets the maximum number of bytes declared by the sender. The actual length may be shorter.
    /// </summary>
    public long MaxStreamLength { get; internal set; }

    /// <summary>
    /// Gets the number of bytes read so far.
    /// </summary>
    public long ReceivedLength { get; internal set; }

    internal int CurrentGene { get; set; }

    internal int CurrentPosition { get; set; }

    private readonly SemaphoreSlim receiveLock = new(1, 1);

    #endregion

    internal void Dispose()
    {
        this.DisposeImmediately();
    }

    /// <summary>
    /// Reads stream bytes into the supplied buffer.
    /// </summary>
    /// <param name="buffer">The destination, which must remain available until the task completes.</param>
    /// <param name="cancellationToken">Stops the local read operation.</param>
    /// <returns>The result and byte count. A Completed result may include final bytes.</returns>
    public async Task<(NetResult Result, int Written)> Receive(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        try
        {
            await this.receiveLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await this.ReceiveCore(buffer, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                this.receiveLock.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            this.ReceiveTransmission.Dispose(NetResult.Canceled);
            return (NetResult.Canceled, 0);
        }
    }

    private async ValueTask<(NetResult Result, int Written)> ReceiveCore(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var r = await this.ReceiveTransmission.ProcessReceive(this, buffer, cancellationToken).ConfigureAwait(false);
        if (r.Result != NetResult.Success)
        {
            if (r.Result == NetResult.Completed ||
                r.Result == NetResult.Canceled)
            {
                Debug.Assert(this.ReceiveTransmission.Mode == NetTransmissionMode.Disposed);
            }
            else
            {
                this.Dispose();
            }
        }

        return r;
    }

    async Task<NetResultAndValue<TReceive>> IReceiveStreamInternal.ReceiveBlock<TReceive>(CancellationToken cancellationToken)
    {
        try
        {
            await this.receiveLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return await this.ReceiveBlockCore<TReceive>(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                this.receiveLock.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            this.ReceiveTransmission.Dispose(NetResult.Canceled);
            return new(NetResult.Canceled);
        }
    }

    private async ValueTask<NetResultAndValue<TReceive>> ReceiveBlockCore<TReceive>(CancellationToken cancellationToken)
    {
        var rentArray = BytePool.Default.Rent(TinyhandSerializer.InitialBufferSize);
        try
        {
            var (result, written) = await this.ReceiveCore(rentArray.AsMemory(0, sizeof(int)).Memory, cancellationToken).ConfigureAwait(false);
            if (result.IsError() || (result == NetResult.Completed && written == 0))
            {
                return new(result);
            }
            else if (written != sizeof(int))
            {
                this.Dispose();
                return new(NetResult.DeserializationFailed);
            }

            var length = BitConverter.ToInt32(rentArray.AsSpan());
            if (length < 0)
            {
                this.Dispose();
                return new(NetResult.DeserializationFailed);
            }

            if (length > this.ReceiveTransmission.Connection.Agreement.MaxBlockSize)
            {
                this.Dispose();
                return new(NetResult.BlockSizeLimit);
            }

            if (length > this.MaxStreamLength - this.ReceivedLength)
            {// Reject a truncated block before renting its claimed payload buffer.
                this.Dispose();
                return new(NetResult.DeserializationFailed);
            }

            var memory = rentArray.AsMemory(sizeof(int));
            if (memory.Length >= length)
            {
                memory = memory.Slice(0, length);
            }
            else
            {
                rentArray.Return();
                rentArray = BytePool.Default.Rent(length);
                memory = rentArray.AsMemory(0, length);
            }

            (result, written) = await this.ReceiveCore(memory.Memory, cancellationToken).ConfigureAwait(false);
            if (result.IsError())
            {
                return new(result);
            }
            else if (written != length)
            {
                this.Dispose();
                return new(NetResult.DeserializationFailed);
            }

            if (!NetHelper.Deserialize<TReceive>(memory, out var value))
            {// Not TryDeserialize, which also fails for nil: a nil block is a valid null (SendBlock(null) writes it). The generated agent rejects it for a non-nullable parameter.
                this.Dispose();
                return new(NetResult.DeserializationFailed);
            }

            this.MaxStreamLength -= this.ReceivedLength;
            this.ReceivedLength = 0;
            return new(NetResult.Success, value!);
        }
        finally
        {
            rentArray.Return();
        }
    }

    internal void DisposeImmediately()
    {
        this.ReceiveTransmission.ProcessDispose();
    }
}
