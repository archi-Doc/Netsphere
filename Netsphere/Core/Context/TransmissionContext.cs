// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Runtime.CompilerServices;
using Netsphere.Core;
using Netsphere.Crypto;

#pragma warning disable SA1401

namespace Netsphere;

/// <summary>
/// Marks a transmission context for internal transport integration.
/// </summary>
public interface ITransmissionContextInternal
{
    // ReceiveStream GetReceiveStream();
}

/// <summary>
/// Represents a request that is being handled on the server: its connection, its streams, and its result.
/// </summary>
/// <remarks>Service methods get it from <see cref="Current"/>; filters and responders receive it as a parameter. Do not use it concurrently, or after the request has been handled.</remarks>
public sealed class TransmissionContext : ITransmissionContextInternal
{
    /// <summary>
    /// Gets the context of the request being handled. Use it only inside a service method, filter, or responder.
    /// </summary>
    /// <remarks>The value flows with <c>await</c>. It is <see langword="null"/> outside a request, and always <see langword="null"/> on the client side.</remarks>
    public static TransmissionContext Current => AsyncLocal.Value!;

    internal static AsyncLocal<TransmissionContext?> AsyncLocal = new();

    internal TransmissionContext(ServerConnection serverConnection, uint transmissionId, uint dataKind, ulong dataId, BytePool.RentedMemory toBeShared)
    {
        this.ServerConnection = serverConnection;
        this.TransmissionId = transmissionId;
        this.DataKind = dataKind;
        this.DataId = dataId;
        this.RentMemory = toBeShared;
        this.IsRequestMemory = true;
    }

    #region FieldAndProperty

    /// <summary>
    /// Gets a value indicating whether the client has authenticated with <see cref="ClientConnection.SetAuthenticationToken(AuthenticationToken)"/>.
    /// </summary>
    public bool IsAuthenticated
        => this.ServerConnection.GetContext().AuthenticationToken is not null;

    /// <summary>
    /// Gets the connection on which the request was received.
    /// </summary>
    public ServerConnection ServerConnection { get; } // => this.ConnectionContext.ServerConnection;

    /// <summary>
    /// Gets the id of the transmission, which is unique within the connection.
    /// </summary>
    public uint TransmissionId { get; }

    /// <summary>
    /// Gets the kind of the request: 0 for a block that is handled by a responder, or 1 for a call or stream that is handled by a service.
    /// </summary>
    public uint DataKind { get; } // 0:Block, 1:RPC, 2:Control

    /// <summary>
    /// Gets the id of the service method or responder.
    /// </summary>
    public ulong DataId { get; }

    /// <summary>
    /// Gets or sets the owned request or response buffer. Return the previous lease before replacing it.
    /// </summary>
    public BytePool.RentedMemory RentMemory
    {
        get
        {
            return field;
        }

        set
        {
            field = value;
            this.IsRequestMemory = false;
        }
    }

    /// <summary>
    /// Gets or sets the result reported to the client if the service method finishes without sending a response itself.
    /// </summary>
    /// <remarks>Set it in filters that do not continue, for example to <see cref="NetResult.NotAuthenticated"/>, and in stream methods that fail. In other service methods the return value determines the result.</remarks>
    public NetResult Result { get; set; }

    /// <summary>
    /// Gets a value indicating whether a response has been sent or a response stream has been opened. Only one response is possible.
    /// </summary>
    public bool IsSent { get; private set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="RentMemory"/> still holds the received request, because neither a filter nor the service method has replaced it.
    /// </summary>
    internal bool IsRequestMemory { get; private set; }

    private ReceiveStream? receiveStream;

    private SendStream? sendStream;

    #endregion

    /*public bool TryGetAuthenticationToken([MaybeNullWhen(false)] out AuthenticationToken authenticationToken)
        => this.ServerConnection.GetContext().TryGetAuthenticationToken(out authenticationToken);*/

    /// <summary>
    /// Determines whether the client has authenticated with a public key.
    /// </summary>
    /// <param name="publicKey">The expected public key.</param>
    /// <returns><see langword="true"/> if the client has authenticated with this key.</returns>
    public bool AuthenticationTokenEquals(SignaturePublicKey publicKey)
        => this.ServerConnection.GetContext().AuthenticationToken is { } t &&
        t.PublicKey.Equals(publicKey);

    /// <summary>
    /// Returns the request buffer to its pool. Responders call this method after they have read <see cref="RentMemory"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Return()
    {
        this.RentMemory = this.RentMemory.Return();
    }

    /// <summary>
    /// Copies a response, reusing the request buffer when it has exclusive ownership and sufficient space.
    /// </summary>
    /// <param name="response">The response bytes, which may overlap the request buffer.</param>
    /// <remarks>Call from the request handler before sending. Do not access this context concurrently.</remarks>
    public void SetResponseMemory(ReadOnlyMemory<byte> response)
    {
        if (response.IsEmpty)
        {
            this.Return();
        }
        else if (this.RentMemory.Owner is { ReferenceCount: 1 } && response.Length <= this.RentMemory.Length)
        {
            response.Span.CopyTo(this.RentMemory.Span);
            this.RentMemory = this.RentMemory.Slice(0, response.Length);
        }
        else
        {
            var owner = BytePool.Default.Rent(response.Length).AsMemory(0, response.Length);
            response.CopyTo(owner.Memory);
            this.Return();
            this.RentMemory = owner;
        }
    }

    /// <summary>
    /// Sets a response, retaining the request lease when the response aliases its buffer.
    /// </summary>
    /// <param name="response">The borrowed request lease (or a slice), or an owned lease for a different buffer.</param>
    /// <remarks>
    /// A response with the same owner is borrowed, regardless of other references to the buffer.
    /// To transfer a separately acquired reference to the same buffer, use <see cref="SetResponseOwnedRentMemory"/>.
    /// Call from the request handler before sending. Do not access this context concurrently.
    /// </remarks>
    public void SetResponseRentMemory(BytePool.RentedMemory response)
    {
        var request = this.RentMemory;
        if (ReferenceEquals(request.Owner, response.Owner))
        {// The handler returned the borrowed request lease itself. Adopt the returned range instead of releasing the array.
            this.RentMemory = response;
            return;
        }

        this.SetResponseOwnedRentMemory(response);
    }

    /// <summary>
    /// Transfers an owned response lease to this context, releasing the previous request lease.
    /// </summary>
    /// <param name="response">An independently owned lease, even when it shares the request buffer.</param>
    /// <remarks>
    /// The caller relinquishes this reference and must not return it after this call.
    /// Do not pass the borrowed request lease; use <see cref="SetResponseRentMemory"/> for that case.
    /// Call from the request handler before sending. Do not access this context concurrently.
    /// </remarks>
    public void SetResponseOwnedRentMemory(BytePool.RentedMemory response)
    {
        this.Return();
        this.RentMemory = response;
    }

    /// <summary>
    /// Sends the response without waiting for its delivery. Responders call this method; service methods return a value instead.
    /// </summary>
    /// <typeparam name="TSend">The type of the response. A <see cref="NetResult"/> is sent as the result of the request.</typeparam>
    /// <param name="data">The response. If it is <see langword="null"/>, the client receives <see cref="NetResult.Success"/> without a value.</param>
    /// <param name="dataId">The data id, which is usually the id of the request.</param>
    /// <returns><see cref="NetResult.Success"/> if sending has started, <see cref="NetResult.InvalidOperation"/> if a response was already sent, or another error.</returns>
    public NetResult SendAndForget<TSend>(TSend data, ulong dataId = 0)
    {
        if (!this.ServerConnection.IsActive)
        {
            return NetResult.Closed;
        }
        else if (this.IsSent)
        {
            return NetResult.InvalidOperation;
        }

        if (typeof(TSend) == typeof(NetResult))
        {
            return this.SendAndForget(BytePool.RentedMemory.Empty, (ulong)Unsafe.As<TSend, NetResult>(ref data));
        }
        else if (data is null)
        {// Without a value, the client receives only the result.
            return this.SendResultAndForget(NetResult.Success);
        }

        if (!NetHelper.TrySerialize(data, out var rentMemory))
        {// Record the failure so that a fallback reply (for example, from InvokeRPC or InvokeStream) does not report success.
            this.Result = NetResult.SerializationFailed;
            return NetResult.SerializationFailed;
        }

        var transmission = this.ServerConnection.TryCreateSendTransmission(this.TransmissionId);
        if (transmission is null)
        {
            rentMemory.Return();
            return NetResult.NoTransmission;
        }

        this.IsSent = true;
        var result = transmission.SendBlock(0, dataId, rentMemory, default);
        rentMemory.Return();
        if (result != NetResult.Success)
        {
            this.ReleaseUnsentTransmission(transmission, result);
        }

        return result; // SendTransmission is automatically disposed either upon completion of transmission or in case of an Ack timeout.
    }

    /// <summary>
    /// Gets the stream sent by the client. Call it in service methods that return <see cref="SendStream"/>.
    /// </summary>
    /// <returns>The stream. Read it until <see cref="NetResult.Completed"/> is returned.</returns>
    /// <exception cref="InvalidOperationException">The request is not a stream.</exception>
    public ReceiveStream GetReceiveStream()
        => this.receiveStream ?? throw new InvalidOperationException();

    /// <summary>
    /// Gets the stream sent by the client. Call it in service methods that return <see cref="SendStreamAndReceive{TReceive}"/>.
    /// </summary>
    /// <typeparam name="TResponse">The type of the response, which must be the type argument of <see cref="SendStreamAndReceive{TReceive}"/>.</typeparam>
    /// <returns>The stream. Read it until <see cref="NetResult.Completed"/> is returned, and then call <see cref="ReceiveStream{TResponse}.SendAndDispose(TResponse)"/>.</returns>
    /// <exception cref="InvalidOperationException">The request is not a stream.</exception>
    public ReceiveStream<TResponse> GetReceiveStream<TResponse>()
        => new ReceiveStream<TResponse>(this, this.GetReceiveStream());

    /// <summary>
    /// Opens the response stream. Call it in service methods that return <see cref="ReceiveStream"/>.
    /// </summary>
    /// <param name="maxLength">The maximum number of bytes to send. It must not exceed <see cref="ConnectionAgreement.MaxStreamLength"/> of the connection.</param>
    /// <param name="dataId">A value that the client can read from <see cref="ReceiveStream.DataId"/>, for example a hash of the data.</param>
    /// <returns>The result, and the stream if successful. Send the data and call <see cref="SendStream.Complete(CancellationToken)"/>; the service method then returns <see langword="null"/>.</returns>
    public (NetResult Result, SendStream? Stream) GetSendStream(long maxLength, ulong dataId = 0)
    {
        if (this.sendStream is not null)
        {
            if (this.sendStream.RemainingLength < maxLength)
            {// Insufficient length.
                return (NetResult.InvalidOperation, default);
            }

            return (NetResult.Success, this.sendStream);
        }

        if (!this.ServerConnection.IsActive)
        {
            return (NetResult.Closed, default);
        }
        else if (!this.ServerConnection.Agreement.CheckStreamLength(maxLength))
        {
            return (NetResult.StreamLengthLimit, default);
        }
        else if (this.IsSent)
        {
            return (NetResult.InvalidOperation, default);
        }

        var sendTransmission = this.ServerConnection.TryCreateSendTransmission(this.TransmissionId);
        if (sendTransmission is null)
        {
            return (NetResult.NoTransmission, default);
        }

        this.IsSent = true;
        var result = sendTransmission.SendStream(maxLength);
        if (result != NetResult.Success)
        {
            sendTransmission.Dispose();
            return (result, default);
        }

        this.sendStream = new SendStream(sendTransmission, maxLength, dataId);
        return (NetResult.Success, this.sendStream);
    }

    /*public async NetTask<NetResult> InternalUpdateAgreement(ulong dataId, CertificateToken<ConnectionAgreement> a1)
    {
        if (!NetHelper.TrySerialize(a1, out var rentMemory))
        {
            return NetResult.SerializationFailed;
        }

        var response = await this.RpcSendAndReceive(rentMemory, dataId).ConfigureAwait(false);
        rentMemory.Return();

        try
        {
            if (response.Result != NetResult.Success)
            {
                return response.Result;
            }

            if (!NetHelper.TryDeserializeNetResult(response.Value.Memory.Span, out var result))
            {
                return NetResult.DeserializationFailed;
            }

            if (result == NetResult.Success)
            {
                this.Agreement.AcceptAll(a1.Target);
                this.ApplyAgreement();
            }

            return result;
        }
        finally
        {
            response.Value.Return();
        }
    }

    public async NetTask<NetResult> InternalConnectBidirectionally(ulong dataId, CertificateToken<ConnectionAgreement>? a1)
    {
        if (!NetHelper.TrySerialize(a1, out var rentMemory))
        {
            return NetResult.SerializationFailed;
        }

        this.PrepareBidirectionally(); // Create the ServerConnection in advance, as packets may not arrive in order.
        var response = await this.RpcSendAndReceive(rentMemory, dataId).ConfigureAwait(false);
        rentMemory.Return();

        try
        {
            if (response.Result != NetResult.Success)
            {
                return response.Result;
            }

            if (!NetHelper.TryDeserializeNetResult(response.Value.Memory.Span, out var result))
            {
                return NetResult.DeserializationFailed;
            }

            if (result == NetResult.Success)
            {
                this.Agreement.EnableBidirectionalConnection = true;
            }

            return result;
        }
        finally
        {
            response.Value.Return();
        }
    }*/

    /*public (NetResult Result, ReceiveStream? Stream) ReceiveStream(long maxLength)
    {
        if (this.Connection.CancellationToken.IsCancellationRequested)
        {
            return (NetResult.Canceled, default);
        }
        else if (!this.Connection.Agreement.CheckStreamLength(maxLength))
        {
            return (NetResult.StreamLengthLimit, default);
        }
        else if (this.receiveTransmission is null)
        {
            return (NetResult.InvalidOperation, default);
        }

        var stream = new ReceiveStream(this.receiveTransmission, this.DataId, maxLength);
        this.receiveTransmission = default;
        return (NetResult.Success, stream);
    }*/

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal NetResult SendResultAndForget(NetResult result)
        => this.SendAndForget(BytePool.RentedMemory.Empty, (ulong)result);

    internal NetResult SendAndForget(BytePool.RentedMemory toBeShared, ulong dataId = 0)
    {
        if (!this.ServerConnection.IsActive)
        {
            return NetResult.Closed;
        }
        else if (this.IsSent)
        {
            return NetResult.InvalidOperation;
        }

        var transmission = this.ServerConnection.TryCreateSendTransmission(this.TransmissionId);
        if (transmission is null)
        {
            return NetResult.NoTransmission;
        }

        this.IsSent = true;
        var result = transmission.SendBlock(0, dataId, toBeShared, default);
        if (result != NetResult.Success)
        {
            this.ReleaseUnsentTransmission(transmission, result);
        }

        return result; // SendTransmission is automatically disposed either upon completion of transmission or in case of an Ack timeout.
    }

    internal NetResult SendAndForgetOrResult(BytePool.RentedMemory toBeShared, NetResult result)
    {// Sends the block, or the error when it cannot be sent (for example, BlockSizeLimit), so that the client does not wait until its timeout.
        var sendResult = this.SendAndForget(toBeShared, (ulong)result);
        if (sendResult != NetResult.Success && !this.IsSent)
        {
            this.SendResultAndForget(sendResult);
        }

        return sendResult;
    }

    internal bool CreateReceiveStream(ReceiveTransmission receiveTransmission, long maxLength)
    {
        if (!this.ServerConnection.IsActive)
        {
            return false;
        }
        else if (!this.ServerConnection.Agreement.CheckStreamLength(maxLength))
        {
            return false;
        }
        else if (this.receiveStream is not null)
        {
            return false;
        }

        this.receiveStream = new ReceiveStream(receiveTransmission, this.DataId, maxLength);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void CheckReceiveStream()
    {
        if (this.Result == NetResult.Success &&
            this.receiveStream is { } stream)
        {// Keep an error that the handler has already set (for example, NotAuthenticated).
            var result = stream.ReceiveTransmission.Result;
            if (result != NetResult.Completed)
            {// Disposal also occurs on cancellation or closure; only Completed means the request was received in full.
                this.Result = result;
            }
        }
    }

    internal void ReturnAndDisposeStream()
    {
        this.Return();

        if (this.receiveStream is not null)
        {
            this.receiveStream.DisposeImmediately();
            this.receiveStream = default;
        }

        if (this.sendStream is not null)
        {
            this.sendStream.Dispose(false);
            this.sendStream = default;
        }
    }

    private void ReleaseUnsentTransmission(SendTransmission transmission, NetResult result)
    {// SendBlock failed before starting, so the transmission is not disposed automatically. Release it so that an error result can still be sent,
     // and record the failure so that a fallback reply (for example, from InvokeRPC or InvokeStream) does not report success.
        transmission.Dispose();
        this.IsSent = false;
        this.Result = result;
    }
}
