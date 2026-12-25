// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Runtime.CompilerServices;

namespace Netsphere.Core;

#pragma warning disable SA1202 // Elements should be ordered by access

/// <summary>
/// Provides shared state and operations for sending a length-limited stream.
/// </summary>
/// <remarks>Concurrent sends are serialized. Await each send when their order matters. Complete the stream once.</remarks>
public abstract class SendStreamBase
{
    internal SendStreamBase(SendTransmission sendTransmission, long maxLength, ulong dataId)
    {
        this.SendTransmission = sendTransmission;
        this.RemainingLength = maxLength;
        this.DataId = dataId;
        this.sentTask = sendTransmission.SentTcs?.Task;
        if (!sendTransmission.Connection.IsServer)
        {
            this.responseSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
            this.receiveTransmission = sendTransmission.Connection.TryCreateReceiveTransmission(sendTransmission.TransmissionId, this.responseSource, requestStream: sendTransmission);
        }
    }

    internal SendTransmission SendTransmission { get; }

    /// <summary>
    /// Gets or sets the id of the service method on the client side, or the value passed to <see cref="TransmissionContext.GetSendStream(long, ulong)"/> on the server side.
    /// </summary>
    public ulong DataId { get; protected set; }

    /// <summary>
    /// Gets the number of bytes that can still be sent.
    /// </summary>
    public long RemainingLength { get; internal set; }

    /// <summary>
    /// Gets the number of bytes sent so far.
    /// </summary>
    public long SentLength { get; internal set; }

    private readonly Task<NetResult>? sentTask;
    private readonly TaskCompletionSource<NetResponse>? responseSource;
    private readonly ReceiveTransmission? receiveTransmission;
    private int completionStarted;

    internal void Dispose(bool disposeTransmission)
    {
        if (disposeTransmission)
        {
            this.SendTransmission.Dispose();
        }
        else
        {// Delay the disposal of SendTransmission until the transmission is complete.
            this.CancelIfIncomplete();
        }

        this.ReleaseResponse();
    }

    /// <summary>
    /// Aborts the stream. The peer receives <see cref="NetResult.Canceled"/>.
    /// </summary>
    /// <param name="cancellationToken">Stops the local operation.</param>
    /// <returns>The result of sending the notification.</returns>
    public Task<NetResult> Cancel(CancellationToken cancellationToken = default)
        => this.SendInternal(DataControl.Cancel, ReadOnlyMemory<byte>.Empty, cancellationToken);

    internal async Task<NetResult> SendInternal(DataControl dataControl, ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
    {
        if (this.responseSource is not null && this.receiveTransmission is null)
        {// The connection was closed while the stream was being created.
            this.Dispose(true);
            return NetResult.Closed;
        }

        var result = await this.SendTransmission.ProcessSend(this, dataControl, buffer, cancellationToken).ConfigureAwait(false);
        if (result == NetResult.Closed && dataControl == DataControl.Valid && buffer.IsEmpty &&
            this.sentTask is { IsCompletedSuccessfully: true } && this.sentTask.Result == NetResult.Success)
        {// An empty write stays a no-op after the final ACK has released the send transmission.
            result = NetResult.Success;
        }

        if (result.IsError())
        {// Error
            this.Dispose(false);
        }
        else if (dataControl == DataControl.Cancel)
        {
            this.ReleaseResponse();
        }

        return result;
    }

    /// <summary>
    /// Sends a chunk within the stream's remaining length.
    /// </summary>
    /// <param name="buffer">The source bytes. Keep them unchanged until the returned task completes.</param>
    /// <param name="cancellationToken">Stops the local send operation.</param>
    /// <returns>The transport result for this chunk.</returns>
    public Task<NetResult> Send(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        => this.SendInternal(DataControl.Valid, buffer, cancellationToken);

    /// <summary>
    /// Sends a serialized value with its length as a part of the stream.
    /// </summary>
    /// <typeparam name="TSend">The type of the value.</typeparam>
    /// <param name="data">The value. Its serialized size must not exceed <see cref="ConnectionAgreement.MaxBlockSize"/>.</param>
    /// <param name="cancellationToken">Stops the local operation and ends the stream.</param>
    /// <returns>The result.</returns>
    public async Task<NetResult> SendBlock<TSend>(TSend data, CancellationToken cancellationToken = default)
    {
        if (!NetHelper.TrySerializeWithLength(data, out var rentMemory))
        {
            return NetResult.SerializationFailed;
        }

        NetResult result;
        try
        {
            if (rentMemory.Length - sizeof(int) > this.SendTransmission.Connection.Agreement.MaxBlockSize)
            {
                return NetResult.BlockSizeLimit;
            }

            result = await this.Send(rentMemory.Memory, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            rentMemory.Return();
        }

        return result;
    }

    /*protected async Task<NetResult> SendControl(DataControl dataControl, CancellationToken cancellationToken)
    {
        if (this.SendTransmission.Mode != NetTransmissionMode.Stream)
        {
            return NetResult.InvalidOperation;
        }

        var result = await this.SendTransmission.ProcessSend(this, dataControl, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false);
        return result;
    }*/

    /// <summary>
    /// Ends the stream and waits for the response.
    /// </summary>
    /// <typeparam name="TReceive">The type of the response.</typeparam>
    /// <param name="cancellationToken">Stops the local wait.</param>
    /// <returns>The result and the response.</returns>
    protected async Task<NetResultAndValue<TReceive>> InternalComplete<TReceive>(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref this.completionStarted, 1) != 0)
        {
            return new(NetResult.InvalidOperation);
        }

        var responseClaimed = false;

        // Stream -> StreamCompleted

        try
        {
            if (this.responseSource is not null && this.receiveTransmission is null)
            {
                return new(NetResult.Closed);
            }

            var result = this.sentTask is { IsCompletedSuccessfully: true } && this.sentTask.Result == NetResult.Success
                ? NetResult.Success
                : await this.SendTransmission.ProcessSend(this, DataControl.Complete, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false);
            if (result == NetResult.Closed && this.sentTask is { IsCompletedSuccessfully: true })
            {// The sender has already been released: by the final ACK, also while the completion operation waits for its send lock, or because the receiver gave up. The connection may still be open.
                result = this.sentTask.Result;
            }

            if (result.IsError() &&
                (result != NetResult.Canceled || this.responseSource is null || cancellationToken.IsCancellationRequested))
            {// Error
                return new(result);
            }

            var connection = this.SendTransmission.Connection;
            if (connection.IsServer)
            {// On the server side, it does not receive completion of the stream since ReceiveTransmission is already consumed.
                result = NetResult.Success;
                if (this.sentTask is { } sentTask)
                {
                    result = sentTask.IsCompletedSuccessfully
                        ? sentTask.Result
                        : await this.SendTransmission.Wait(sentTask, -1, cancellationToken).ConfigureAwait(false);
                }

                return new(result);
            }

            if (result.IsError())
            {// The peer has discarded the stream, for example because the service has rejected the call. Its response, which may already be here, tells the reason.
                this.SendTransmission.Dispose();
            }

            NetResponse response;
            var tcs = this.responseSource!;
            using (var receiveTransmission = this.receiveTransmission)
            {
                if (receiveTransmission is null)
                {
                    return new(NetResult.Closed);
                }

                try
                {
                    responseClaimed = true;
                    response = await receiveTransmission.Wait(tcs.Task, -1, cancellationToken).ConfigureAwait(false);
                    if (response.IsFailure)
                    {
                        response.Return();
                        return new(result.IsError() ? result : response.Result);
                    }
                }
                catch
                {
                    return new(NetResult.Canceled);
                }
            }

            if (typeof(TReceive) == typeof(NetResult))
            {// In the current implementation, the value of NetResult is assigned to DataId.
                response.Return();
                var netResult = (NetResult)response.DataId;
                return new(NetResult.Success, Unsafe.As<NetResult, TReceive>(ref netResult));
            }

            if (response.Received.Memory.Length == 0)
            {
                response.Return();
                return new((NetResult)response.DataId);
            }

            if (!NetHelper.TryDeserialize<TReceive>(response.Received, out var receive))
            {
                response.Return();
                return new(NetResult.DeserializationFailed);
            }

            response.Return();
            return new(NetResult.Success, receive);
        }
        finally
        {
            if (cancellationToken.IsCancellationRequested)
            {// Only the local operation has stopped: data that has been queued is still delivered.
                this.CancelIfIncomplete();
            }
            else
            {
                this.SendTransmission.Dispose();
            }

            this.receiveTransmission?.Dispose();
            if (!responseClaimed && this.responseSource is { } source)
            {
                ReturnUnclaimedResponse(source.Task);
            }
        }
    }

    private static void ReturnUnclaimedResponse(Task<NetResponse> task)
        => _ = task.ContinueWith(static completed => completed.Result.Return(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);

    private void CancelIfIncomplete()
    {// Tells the peer that the rest of the stream will not follow, so that it does not wait until its timeout.
        var transmission = this.SendTransmission;
        if (transmission.Mode != NetTransmissionMode.Stream)
        {
            return;
        }

        if (transmission.GeneSerialMax == 0 && !transmission.Connection.IsServer)
        {// The peer does not know this stream yet.
            transmission.Dispose();
        }
        else if (!transmission.TrySendControl(this, DataControl.Cancel))
        {// The send window is full.
            _ = this.CancelWhenPossible();
        }
    }

    private async Task CancelWhenPossible()
    {
        using var timeout = new CancellationTokenSource(NetConstants.DefaultTransmissionTimeout);
        var result = await this.SendTransmission.ProcessSend(this, DataControl.Cancel, ReadOnlyMemory<byte>.Empty, timeout.Token).ConfigureAwait(false);
        if (result.IsError())
        {
            this.SendTransmission.Dispose();
        }
    }

    private void ReleaseResponse()
    {
        this.receiveTransmission?.Dispose();
        if (Interlocked.Exchange(ref this.completionStarted, 1) == 0 && this.responseSource is { } source)
        {
            ReturnUnclaimedResponse(source.Task);
        }
    }
}
