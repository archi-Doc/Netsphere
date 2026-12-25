// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Runtime.CompilerServices;
using Netsphere.Core;
using Netsphere.Crypto;
using Netsphere.Internal;
using Netsphere.Packet;

namespace Netsphere;

/// <summary>
/// Represents the client side of a connection, which calls services and exchanges blocks and streams.
/// </summary>
/// <remarks>
/// Get a connection from <see cref="NetTerminal.Connect"/>, which can return the same instance to several callers. Dispose it once for each successful call.<br/>
/// Operations can overlap, up to <see cref="ConnectionAgreement.MaxTransmissions"/>. Further operations wait, except those that open a stream to the peer or use a <see cref="ResponseChannel{TResponse}"/>: they report <see cref="NetResult.NoTransmission"/> at once.<br/>
/// A request returns <see cref="NetResult.Timeout"/> when the connected node neither acknowledges it nor sends a part of the response for <see cref="ConnectionAgreement.TransmissionTimeout"/>. Pass a cancellation token to limit the whole operation.
/// </remarks>
[ValueLinkObject(Isolation = IsolationLevel.Serializable, Restricted = true)]
public sealed partial class ClientConnection : Connection, IClientConnectionInternal, IEquatable<ClientConnection>, IComparable<ClientConnection>
{
    #region FieldAndProperty

    /// <inheritdoc/>
    public override bool IsClient => true;

    /// <inheritdoc/>
    public override bool IsServer => false;

    /// <summary>
    /// Gets the server side of this connection, or <see langword="null"/> until <see cref="PrepareBidirectionalConnection"/> is called.
    /// </summary>
    public ServerConnection? BidirectionalConnection
    {
        get => Volatile.Read(ref this.bidirectionalConnection);
        internal set => Interlocked.Exchange(ref this.bidirectionalConnection, value);
    } // lock (this.ConnectionTerminal.serverConnections.SyncObject)

    /// <summary>
    /// Gets a token that is canceled when the connection is closed or disposed. A reopened connection has a new token.
    /// </summary>
    public CancellationToken CancellationToken => this.cts.Token;

    /// <summary>
    /// Gets a value indicating whether this is the opposite side of a connection that the peer has opened. It belongs to that connection, so it is not returned by <see cref="NetTerminal.Connect"/>.
    /// </summary>
    internal bool IsReverse { get; }

    /// <summary>
    /// Gets or sets a value indicating whether <see cref="NetTerminal.ConnectForRelay"/> created this connection in order to add a relay to a circuit. It belongs to the circuit, which changes its route and closes it, so it is not returned by <see cref="NetTerminal.Connect"/>.
    /// </summary>
    internal bool IsRelayControl { get; set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="SendOpeningKnock"/> has something to do.
    /// </summary>
    internal bool IsOpeningKnockPending
        => Volatile.Read(ref this.openingKnocks) > 0;

    /// <summary>
    /// Gets or sets the time of the closing after which the peer keeps its side for a while, so that the connection can be opened again without a handshake.<br/>
    /// A later closing does not change it if no packet of the peer has arrived since the connection was opened again: the peer may not know that it was open, and it releases its side as if nothing had happened.
    /// </summary>
    internal long ClosedMics { get; set; } // lock (this.clientConnections.SyncObject)

    private const int MaxOpeningKnocks = (int)(NetConstants.ConnectionClosedToDisposalMics / 1_000_000); // One per second: the peer releases its closed side after this time.

    private CancellationTokenSource cts = new();

    private int openCount;

    private long openedAgainMics; // When the application opened the closed connection again, or 0.

    private int openingKnocks; // How many knocks can still tell the peer that Connect() has returned the connection again.

    private uint openingRequestId; // The last request before that.

    private int openingSendCount; // The number of genes that had been sent before that.

    private ServerConnection? bidirectionalConnection;

    private ClientConnectionContext context;

    #endregion

    [Link(Primary = true, Type = ChainType.Unordered, TargetMember = "ConnectionId")]
    [Link(Type = ChainType.Unordered, Name = "DestinationEndpoint", TargetMember = "DestinationEndpoint")]
    internal ClientConnection(PacketTerminal packetTerminal, ConnectionTerminal connectionTerminal, ulong connectionId, NetNode node, NetEndpoint endPoint)
        : base(packetTerminal, connectionTerminal, connectionId, node, endPoint)
    {
        this.context = this.NetBase.NewClientConnectionContext(this);
    }

    internal ClientConnection(ServerConnection serverConnection)
        : base(serverConnection)
    {// Bidirectional
        this.IsReverse = true;
        this.context = this.NetBase.NewClientConnectionContext(this);
        this.BidirectionalConnection = serverConnection;
    }

    /// <summary>
    /// Releases one reference acquired by <see cref="NetTerminal.Connect(NetNode, Connection.ConnectMode, int, EndpointResolution)"/>.
    /// </summary>
    /// <remarks>The connection is closed when its last reference is released. Call this method once for each successful <c>Connect</c>, even when several calls returned the same instance.</remarks>
    public override void Dispose()
    {
        this.ConnectionTerminal.CloseInternal(this, true, releaseReference: true);
    }

    /// <summary>
    /// Gets the context of this connection, for example to read the authentication token.
    /// </summary>
    /// <returns>The context created by <see cref="NetUnit.NewClientConnectionContext"/>.</returns>
    public ClientConnectionContext GetContext()
        => this.context;

    /// <summary>
    /// Gets the context of this connection as an application-defined type.
    /// </summary>
    /// <typeparam name="TContext">The type created by <see cref="NetUnit.NewClientConnectionContext"/>.</typeparam>
    /// <returns>The context.</returns>
    /// <exception cref="InvalidCastException">The context has another type.</exception>
    public TContext GetContext<TContext>()
        where TContext : ClientConnectionContext
        => (TContext)this.context;

    /// <summary>
    /// Creates a proxy that calls a service of the connected node.
    /// </summary>
    /// <typeparam name="TService">The service interface marked with <see cref="NetServiceAttribute"/>.</typeparam>
    /// <returns>A lightweight generated proxy bound to this connection. It can be kept and shared by concurrent callers.</returns>
    /// <remarks>This method does not communicate. A call returns <see cref="NetResult.NoNetService"/> (or the default value of <c>Task&lt;T&gt;</c> methods) when the service is not enabled on the connected node.</remarks>
    /// <exception cref="InvalidOperationException">The source generator has not generated a proxy for the interface.</exception>
    public TService GetService<TService>()
        where TService : INetService
        => StaticNetService.CreateFrontend<TService>(this);

    /// <summary>
    /// Waits until no receive transmissions remain, or polling stops because of cancellation or shutdown.
    /// </summary>
    /// <param name="cancellationToken">
    /// The token used to stop polling.
    /// </param>
    /// <returns>
    /// A task representing the wait. Callback completion is not guaranteed; await a callback-owned signal when needed.
    /// </returns>
    public async Task WaitForReceiveCompletion(CancellationToken cancellationToken = default)
    {
        if (this.ReceiveTransmissionsCount == 0)
        {
            return;
        }

        while (await this.NetTerminal.Delay100ms(cancellationToken).ConfigureAwait(false))
        {
            if (this.ReceiveTransmissionsCount == 0)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Sends a serialized block to the <see cref="INetResponder"/> with the same data id, and waits until it has been delivered.
    /// </summary>
    /// <typeparam name="TSend">The type of the data. It must be serializable by Tinyhand.</typeparam>
    /// <param name="data">The data to send.</param>
    /// <param name="dataId">The data id of the responder. Unlike the other methods, zero is sent as it is.</param>
    /// <param name="cancellationToken">Stops the local wait.</param>
    /// <returns><see cref="NetResult.Success"/> after the peer acknowledged the whole block. It does not tell whether the data was processed.</returns>
    public async Task<NetResult> Send<TSend>(TSend data, ulong dataId = 0, CancellationToken cancellationToken = default)
    {
        if (!this.IsActive)
        {
            return NetResult.Closed;
        }

        if (!NetHelper.TrySerialize(data, out var rentMemory))
        {
            return NetResult.SerializationFailed;
        }

        var timeout = this.Agreement.TransmissionTimeout;
        using (var transmissionAndTimeout = await this.TryCreateSendTransmission(timeout, cancellationToken).ConfigureAwait(false))
        {
            if (transmissionAndTimeout.Transmission is null)
            {
                rentMemory.Return();
                return transmissionAndTimeout.Result;
            }

            var tcs = new TaskCompletionSource<NetResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            var result = transmissionAndTimeout.Transmission.SendBlock(0, dataId, rentMemory, tcs);
            rentMemory.Return();
            if (result != NetResult.Success)
            {
                return result;
            }

            var startedMics = Mics.FastSystem;
            var wait = transmissionAndTimeout.Timeout;
            while (true)
            {// The time limit applies while the peer is silent. While it acknowledges the block, the wait ends when no acknowledgement arrives for the timeout.
                try
                {
                    result = await tcs.Task.WaitAsync(wait, cancellationToken).ConfigureAwait(false);
                    break;
                }
                catch (TimeoutException)
                {
                    wait = ReceiveTransmission.GetIdleWait(startedMics, Volatile.Read(ref transmissionAndTimeout.Transmission.AckedMics), timeout);
                    if (wait == TimeSpan.Zero)
                    {
                        return NetResult.Timeout;
                    }
                }
                catch
                {
                    return NetResult.Canceled;
                }
            }

            return result;
        }
    }

    /// <summary>
    /// Sends a serialized block to the <see cref="INetResponder"/> with the same data id, and receives its response.
    /// </summary>
    /// <typeparam name="TSend">The type of the request. It must be serializable by Tinyhand.</typeparam>
    /// <typeparam name="TReceive">The type of the response. Specify <see cref="NetResult"/> to receive only the result.</typeparam>
    /// <param name="data">The request.</param>
    /// <param name="dataId">The data id of the responder, or zero to use the id derived from both types, which <see cref="SyncResponder{TSend, TReceive}"/> and <see cref="AsyncResponder{TSend, TReceive}"/> use.</param>
    /// <param name="cancellationToken">Stops the local wait. The peer may still process the request.</param>
    /// <returns>The result and the response. <see cref="NetResult.Timeout"/> is also returned when no responder is registered for the id.</returns>
    public async Task<NetResultAndValue<TReceive>> SendAndReceive<TSend, TReceive>(TSend data, ulong dataId = 0, CancellationToken cancellationToken = default)
    {
        if (!this.IsActive)
        {
            return new(NetResult.Closed);
        }

        dataId = dataId != 0 ? dataId : NetHelper.GetDataId<TSend, TReceive>();
        if (!NetHelper.TrySerialize(data, out var rentMemory))
        {
            return new(NetResult.SerializationFailed);
        }

        NetResponse response;
        var timeout = this.Agreement.TransmissionTimeout;
        using (var transmissionAndTimeout = await this.TryCreateSendTransmission(timeout, cancellationToken).ConfigureAwait(false))
        {
            if (transmissionAndTimeout.Transmission is null)
            {
                rentMemory.Return();
                return new(transmissionAndTimeout.Result);
            }

            var tcs = new TaskCompletionSource<NetResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var receiveTransmission = this.TryCreateReceiveTransmission(transmissionAndTimeout.Transmission.TransmissionId, tcs, requestStream: transmissionAndTimeout.Transmission))
            {
                if (receiveTransmission is null)
                {
                    rentMemory.Return();
                    return new(NetResult.Closed);
                }

                var result = transmissionAndTimeout.Transmission.SendBlock(0, dataId, rentMemory, default);
                rentMemory.Return();
                if (result != NetResult.Success)
                {
                    return new(result);
                }

                try
                {
                    response = await receiveTransmission.Wait(tcs.Task, transmissionAndTimeout.Timeout, cancellationToken, timeout).ConfigureAwait(false);
                    if (response.IsFailure)
                    {
                        return new(response.Result);
                    }
                }
                catch (TimeoutException)
                {
                    return new(NetResult.Timeout);
                }
                catch
                {
                    return new(NetResult.Canceled);
                }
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

    /*public async Task<(NetResult Result, SendStream? Stream)> SendBlockAndStream<TSend>(TSend data, long maxLength, ulong dataId = 0)
    {
        if (!NetHelper.TrySerializeWithLength(data, out var rentMemory))
        {
            return (NetResult.SerializationFailed, default);
        }

        if (rentMemory.Length > this.Agreement.MaxBlockSize)
        {
            return (NetResult.BlockSizeLimit, default);
        }

        try
        {
            var (result, stream) = await this.SendStream(rentMemory.Length + maxLength, dataId).ConfigureAwait(false);
            if (result != NetResult.Success || stream is null)
            {
                return (result, default);
            }

            result = await stream.Send(rentMemory.Memory);
            if (result != NetResult.Success)
            {
                return (result, default);
            }

            return (result, stream);
        }
        finally
        {
            rentMemory.Return();
        }
    }*/

    /*public async Task<(NetResult Result, SendStream? Stream)> SendStream(long maxLength, ulong dataId = 0)
    {
        if (!this.IsActive)
        {
            return (NetResult.Closed, default);
        }

        if (!this.Agreement.CheckStreamLength(maxLength))
        {
            return (NetResult.StreamLengthLimit, default);
        }

        var timeout = this.NetBase.DefaultSendTimeout;
        var transmissionAndTimeout = await this.TryCreateSendTransmission(timeout).ConfigureAwait(false);
        if (transmissionAndTimeout.Transmission is null)
        {
            return (NetResult.NoTransmission, default);
        }

        var tcs = new TaskCompletionSource<NetResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        var result = transmissionAndTimeout.Transmission.SendStream(maxLength, tcs);
        if (result != NetResult.Success)
        {
            transmissionAndTimeout.Transmission.Dispose();
            return (result, default);
        }

        return (NetResult.Success, new SendStream(transmissionAndTimeout.Transmission, maxLength, dataId));
    }*/

    /// <summary>
    /// Opens a stream to a service method. Generated proxies call this method; applications usually call the service method instead.
    /// </summary>
    /// <param name="maxLength">The maximum number of bytes to send. It must not exceed <see cref="ConnectionAgreement.MaxStreamLength"/> of the connection.</param>
    /// <param name="dataId">The id of the service method. Streams from a client are not delivered to responders.</param>
    /// <returns>The result, and the stream if successful.</returns>
    public (NetResult Result, SendStream? Stream) SendStream(long maxLength, ulong dataId = 0)
    {
        var r = this.PrepareSendStream(maxLength);
        if (r.SendTransmission is null)
        {
            return (r.Result, default);
        }

        return new(NetResult.Success, new SendStream(r.SendTransmission, maxLength, dataId));
    }

    /// <summary>
    /// Opens a stream to a service method that responds after the stream. Generated proxies call this method; applications usually call the service method instead.
    /// </summary>
    /// <typeparam name="TReceive">The type of the response.</typeparam>
    /// <param name="maxLength">The maximum number of bytes to send. It must not exceed <see cref="ConnectionAgreement.MaxStreamLength"/> of the connection.</param>
    /// <param name="dataId">The id of the service method.</param>
    /// <returns>The result, and the stream if successful.</returns>
    public (NetResult Result, SendStreamAndReceive<TReceive>? Stream) SendStreamAndReceive<TReceive>(long maxLength, ulong dataId = 0)
    {
        var r = this.PrepareSendStream(maxLength);
        if (r.SendTransmission is null)
        {
            return (r.Result, default);
        }

        return new(NetResult.Success, new SendStreamAndReceive<TReceive>(r.SendTransmission, maxLength, dataId));
    }

    /// <summary>
    /// Opens a stream to a service method and sends the arguments of the method as its first block. Generated proxies call this method; applications usually call the service method instead.
    /// </summary>
    /// <typeparam name="TSend">The type of the first block.</typeparam>
    /// <param name="data">The first block.</param>
    /// <param name="maxLength">The maximum number of bytes to send after the first block. The size of the first block counts toward <see cref="ConnectionAgreement.MaxStreamLength"/>.</param>
    /// <param name="dataId">The id of the service method.</param>
    /// <returns>The result, and the stream if successful.</returns>
    public async Task<(NetResult Result, SendStream? Stream)> SendBlockAndStream<TSend>(TSend data, long maxLength, ulong dataId = 0)
    {
        if (!NetHelper.TrySerializeWithLength(data, out var rentMemory))
        {
            return (NetResult.SerializationFailed, default);
        }

        try
        {
            if (rentMemory.Length - sizeof(int) > this.Agreement.MaxBlockSize)
            {
                return (NetResult.BlockSizeLimit, default);
            }

            if (maxLength < 0 || maxLength > long.MaxValue - rentMemory.Length)
            {
                return (NetResult.StreamLengthLimit, default);
            }

            var (result, stream) = this.SendStream(rentMemory.Length + maxLength, dataId);
            if (result != NetResult.Success || stream is null)
            {
                return (result, default);
            }

            result = await stream.Send(rentMemory.Memory).ConfigureAwait(false);
            if (result != NetResult.Success)
            {
                return (result, default);
            }

            return (result, stream);
        }
        finally
        {
            rentMemory.Return();
        }
    }

    /// <summary>
    /// Opens a stream to a service method that responds after the stream, and sends the arguments of the method as its first block. Generated proxies call this method; applications usually call the service method instead.
    /// </summary>
    /// <typeparam name="TSend">The type of the first block.</typeparam>
    /// <typeparam name="TReceive">The type of the response.</typeparam>
    /// <param name="data">The first block.</param>
    /// <param name="maxLength">The maximum number of bytes to send after the first block. The size of the first block counts toward <see cref="ConnectionAgreement.MaxStreamLength"/>.</param>
    /// <param name="dataId">The id of the service method.</param>
    /// <returns>The result, and the stream if successful.</returns>
    public async Task<(NetResult Result, SendStreamAndReceive<TReceive>? Stream)> SendBlockAndStreamAndReceive<TSend, TReceive>(TSend data, long maxLength, ulong dataId = 0)
    {
        if (!NetHelper.TrySerializeWithLength(data, out var rentMemory))
        {
            return (NetResult.SerializationFailed, default);
        }

        try
        {
            if (rentMemory.Length - sizeof(int) > this.Agreement.MaxBlockSize)
            {
                return (NetResult.BlockSizeLimit, default);
            }

            if (maxLength < 0 || maxLength > long.MaxValue - rentMemory.Length)
            {
                return (NetResult.StreamLengthLimit, default);
            }

            var (result, stream) = this.SendStreamAndReceive<TReceive>(rentMemory.Length + maxLength, dataId);
            if (result != NetResult.Success || stream is null)
            {
                return (result, default);
            }

            result = await stream.Send(rentMemory.Memory).ConfigureAwait(false);
            if (result != NetResult.Success)
            {
                return (result, default);
            }

            return (result, stream);
        }
        finally
        {
            rentMemory.Return();
        }
    }

    /// <summary>
    /// Sends a serialized block to the <see cref="INetResponder"/> with the same data id, and receives a stream as its response.
    /// </summary>
    /// <typeparam name="TSend">The type of the request. It must be serializable by Tinyhand.</typeparam>
    /// <param name="packet">The request.</param>
    /// <param name="dataId">The data id of the responder.</param>
    /// <param name="cancellationToken">Stops the local wait for the stream. The peer may still process the request.</param>
    /// <returns>The result, and the stream if successful. Read it until <see cref="NetResult.Completed"/> is returned, or cancel a read to abandon it.</returns>
    public async Task<(NetResult Result, ReceiveStream? Stream)> SendAndReceiveStream<TSend>(TSend packet, ulong dataId = 0, CancellationToken cancellationToken = default)
    {
        if (!this.IsActive)
        {
            return (NetResult.Closed, default);
        }

        if (!NetHelper.TrySerialize(packet, out var rentMemory))
        {
            return (NetResult.SerializationFailed, default);
        }

        NetResponse response;
        ReceiveTransmission? receiveTransmission;
        var timeout = this.Agreement.TransmissionTimeout;
        using (var transmissionAndTimeout = await this.TryCreateSendTransmission(timeout, cancellationToken).ConfigureAwait(false))
        {
            if (transmissionAndTimeout.Transmission is null)
            {
                rentMemory.Return();
                return (transmissionAndTimeout.Result, default);
            }

            var tcs = new TaskCompletionSource<NetResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            receiveTransmission = this.TryCreateReceiveTransmission(transmissionAndTimeout.Transmission.TransmissionId, tcs, requestStream: transmissionAndTimeout.Transmission);
            if (receiveTransmission is null)
            {
                rentMemory.Return();
                return (NetResult.Closed, default);
            }

            var result = transmissionAndTimeout.Transmission.SendBlock(0, dataId, rentMemory, default);
            rentMemory.Return();
            if (result != NetResult.Success)
            {
                receiveTransmission.Dispose();
                return (result, default);
            }

            try
            {
                response = await receiveTransmission.Wait(tcs.Task, transmissionAndTimeout.Timeout, cancellationToken, timeout).ConfigureAwait(false);
                if (response.IsFailure || !response.Received.IsEmpty)
                {// Failure or not stream.
                    response.Return();
                    receiveTransmission.Dispose();
                    return new(response.IsFailure ? response.Result : NetResult.InvalidData, default);
                }
            }
            catch (TimeoutException)
            {
                receiveTransmission.Dispose();
                return (NetResult.Timeout, default);
            }
            catch
            {
                receiveTransmission.Dispose();
                return (NetResult.Canceled, default);
            }
        }

        if (response.Received.Owner is not null)
        {// An empty block response: the peer returned a result (DataId) without opening a stream.
            response.Return();
            receiveTransmission.Dispose();
            return ((NetResult)response.DataId, default);
        }

        var stream = new ReceiveStream(receiveTransmission, response.DataId, response.Additional);
        return new(NetResult.Success, stream);
    }

    /*public async Task<NetResult> UpdateAgreement(CertificateToken<ConnectionAgreement> token)
    {
        var r = await this.SendAndReceive<CertificateToken<ConnectionAgreement>, bool>(token, ConnectionAgreement.UpdateId).ConfigureAwait(false);
        if (r.Result == NetResult.Success && r.Value)
        {
            this.Agreement.AcceptAll(token.Target);
            this.ApplyAgreement();
        }

        return r.Result;
    }

    public async Task<NetResult> ConnectBidirectionally(CertificateToken<ConnectionAgreement>? token)
    {
        this.PrepareBidirectionalConnection(); // Create the ServerConnection in advance, as packets may not arrive in order.

        var r = await this.SendAndReceive<CertificateToken<ConnectionAgreement>?, bool>(token, ConnectionAgreement.BidirectionalId).ConfigureAwait(false);
        if (r.Result == NetResult.Success)
        {
            if (r.Value)
            {
                this.Agreement.EnableBidirectionalConnection = true;
                return NetResult.Success;
            }
            else
            {
                return NetResult.NotAuthorized;
            }
        }

        return r.Result;
    }*/

    /// <summary>
    /// Verifies a token for this connection and caches it only after the server accepts it.
    /// </summary>
    /// <param name="token">A token signed for this connection (<see cref="AuthenticationToken.CreateAndSign(SeedKey, Connection)"/> with this connection).</param>
    /// <returns>Success for the established identity, InvalidData for an invalid token, or InvalidOperation for a different identity.</returns>
    public async Task<NetResult> SetAuthenticationToken(AuthenticationToken token)
    {
        if (token.Equals(this.context.AuthenticationToken))
        {// Identical token
            return NetResult.Success;
        }

        var r = await this.SendAndReceive<AuthenticationToken, NetResult>(token, ConnectionAgreement.AuthenticationTokenId).ConfigureAwait(false);
        if (r.Result == NetResult.Success)
        {
            if (r.Value == NetResult.Success)
            {
                this.context.AuthenticationToken = token;
            }

            return r.Value;
        }

        return r.Result;
    }

    async Task<(NetResult Result, ulong DataId, BytePool.RentedMemory Value)> IClientConnectionInternal.RpcSendAndReceive(BytePool.RentedMemory data, ulong dataId, CancellationToken cancellationToken)
    {
        if (!this.IsActive)
        {
            return new(NetResult.Closed, 0, default);
        }

        NetResponse response;
        var timeout = this.Agreement.TransmissionTimeout;
        using (var transmissionAndTimeout = await this.TryCreateSendTransmission(timeout, cancellationToken).ConfigureAwait(false))
        {
            if (transmissionAndTimeout.Transmission is null)
            {
                return new(transmissionAndTimeout.Result, 0, default);
            }

            var tcs = new TaskCompletionSource<NetResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (var receiveTransmission = this.TryCreateReceiveTransmission(transmissionAndTimeout.Transmission.TransmissionId, tcs, requestStream: transmissionAndTimeout.Transmission))
            {
                if (receiveTransmission is null)
                {
                    return new(NetResult.Closed, 0, default);
                }

                var result = transmissionAndTimeout.Transmission.SendBlock(1, dataId, data, default);
                if (result != NetResult.Success)
                {
                    return new(result, 0, default);
                }

                try
                {
                    response = await receiveTransmission.Wait(tcs.Task, transmissionAndTimeout.Timeout, cancellationToken, timeout).ConfigureAwait(false);
                    if (response.IsFailure)
                    {
                        return new(response.Result, 0, default);
                    }
                }
                catch (TimeoutException)
                {
                    return new(NetResult.Timeout, 0, default);
                }
                catch
                {
                    return new(NetResult.Canceled, 0, default);
                }
            }
        }

        return new(NetResult.Success, response.DataId, response.Received);
    }

    void IClientConnectionInternal.RpcSendAndReceive2(BytePool.RentedMemory data, ulong dataId, IResponseChannelInternal channel)
    {
        if (!this.IsActive)
        {
            channel.Invoke(NetResult.Closed);
            return;
        }

        var sendTransmission = this.TryCreateSendTransmission(); // A Transmission that was not released because sending did not complete will be released when the Connection is closed or when ConnectionTerminal.Clean() is called.
        if (sendTransmission is null)
        {
            channel.Invoke(this.NoTransmissionResult());
            return;
        }

        var receiveTransmission = this.TryCreateReceiveTransmission(sendTransmission.TransmissionId, default, channel, sendTransmission);
        if (receiveTransmission is null)
        {
            sendTransmission.Dispose();
            channel.Invoke(NetResult.Closed);
            return;
        }

        var result = sendTransmission.SendBlock(1, dataId, data, default);
        if (result != NetResult.Success)
        {
            sendTransmission.Dispose();
            receiveTransmission.Dispose(result);
        }
    }

    async Task<(NetResult Result, ReceiveStream? Stream)> IClientConnectionInternal.RpcSendAndReceiveStream(BytePool.RentedMemory data, ulong dataId, CancellationToken cancellationToken)
    {
        if (!this.IsActive)
        {
            return (NetResult.Closed, default);
        }

        NetResponse response;
        ReceiveTransmission? receiveTransmission;
        var timeout = this.Agreement.TransmissionTimeout;
        using (var transmissionAndTimeout = await this.TryCreateSendTransmission(timeout, cancellationToken).ConfigureAwait(false))
        {
            if (transmissionAndTimeout.Transmission is null)
            {
                return (transmissionAndTimeout.Result, default);
            }

            var tcs = new TaskCompletionSource<NetResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            receiveTransmission = this.TryCreateReceiveTransmission(transmissionAndTimeout.Transmission.TransmissionId, tcs, requestStream: transmissionAndTimeout.Transmission);
            if (receiveTransmission is null)
            {
                return (NetResult.Closed, default);
            }

            var result = transmissionAndTimeout.Transmission.SendBlock(1, dataId, data, default);
            if (result != NetResult.Success)
            {
                receiveTransmission.Dispose();
                return (result, default);
            }

            try
            {
                response = await receiveTransmission.Wait(tcs.Task, transmissionAndTimeout.Timeout, cancellationToken, timeout).ConfigureAwait(false);
                if (response.IsFailure || !response.Received.IsEmpty)
                {// Failure or not stream.
                    response.Return();
                    receiveTransmission.Dispose();
                    return new(response.IsFailure ? response.Result : NetResult.InvalidData, default);
                }
            }
            catch (TimeoutException)
            {
                receiveTransmission.Dispose();
                return (NetResult.Timeout, default);
            }
            catch
            {
                receiveTransmission.Dispose();
                return (NetResult.Canceled, default);
            }
        }

        if (response.Received.Owner is not null)
        {// An empty block response: the service returned a result (DataId) without opening a stream.
            response.Return();
            receiveTransmission.Dispose();
            return ((NetResult)response.DataId, default);
        }

        var stream = new ReceiveStream(receiveTransmission, response.DataId, response.Additional);
        return new(NetResult.Success, stream);
    }

    async Task<NetResult> IClientConnectionInternal.UpdateAgreement(ulong dataId, CertificateToken<ConnectionAgreement> a1)
    {
        if (!NetHelper.TrySerialize(a1, out var rentMemory))
        {
            return NetResult.SerializationFailed;
        }

        var response = await ((IClientConnectionInternal)this).RpcSendAndReceive(rentMemory, dataId).ConfigureAwait(false);
        rentMemory.Return();

        try
        {
            if (response.Result != NetResult.Success)
            {
                return response.Result;
            }

            NetHelper.DeserializeNetResult(response.DataId, response.Value.Memory.Span, out var result);
            if (result == NetResult.Success)
            {
                this.Agreement.AcceptAll(a1.Target);
                // this.ApplyAgreement();
            }

            return result;
        }
        finally
        {
            response.Value.Return();
        }
    }

    async Task<NetResult> IClientConnectionInternal.ConnectBidirectionally(ulong dataId, CertificateToken<ConnectionAgreement>? a1)
    {
        if (!this.IsActive)
        {
            return NetResult.Closed;
        }

        if (!NetHelper.TrySerialize(a1, out var rentMemory))
        {
            return NetResult.SerializationFailed;
        }

        (NetResult Result, ulong DataId, BytePool.RentedMemory Value) response;
        try
        {
            this.PrepareBidirectionalConnection(); // Create the ServerConnection in advance, as packets may not arrive in order.
            response = await ((IClientConnectionInternal)this).RpcSendAndReceive(rentMemory, dataId).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) when (!this.IsActive)
        {
            return NetResult.Closed;
        }
        finally
        {
            rentMemory.Return();
        }

        try
        {
            if (response.Result != NetResult.Success)
            {
                return response.Result;
            }

            NetHelper.DeserializeNetResult(response.DataId, response.Value.Memory.Span, out var result);
            if (result == NetResult.Success)
            {
                this.Agreement.EnableBidirectionalConnection = true;
                if (a1 is not null)
                {
                    this.Agreement.AcceptAll(a1.Target);
                    // this.ApplyAgreement();
                }
            }

            return result;
        }
        finally
        {
            response.Value.Return();
        }
    }

    /// <summary>
    /// Gets the server side of this connection, which lets the connected node call services of this node.
    /// </summary>
    /// <returns>The server connection. Repeated calls return the same instance while the connection is open.</returns>
    /// <remarks>No service is enabled on it. Call <see cref="ServerConnectionContext.EnableNetService{TService}"/> of its context for each service that the connected node may call, and do so before the node is asked to call back.</remarks>
    /// <exception cref="ObjectDisposedException">The connection is closed.</exception>
    public ServerConnection PrepareBidirectionalConnection()
        => this.ConnectionTerminal.PrepareBidirectionalConnection(this);

    /// <summary>
    /// Determines whether both instances have the same connection id.
    /// </summary>
    /// <param name="other">The connection to compare.</param>
    /// <returns><see langword="true"/> if the ids are equal.</returns>
    public bool Equals(ClientConnection? other)
    {
        if (other is null)
        {
            return false;
        }

        return this.ConnectionId == other.ConnectionId;
    }

    /// <inheritdoc/>
    public override int GetHashCode()
        => (int)this.ConnectionId;

    /// <summary>
    /// Compares the connection ids.
    /// </summary>
    /// <param name="other">The connection to compare.</param>
    /// <returns>A negative value, zero, or a positive value.</returns>
    public int CompareTo(ClientConnection? other)
    {
        if (other is null)
        {
            return 1;
        }

        if (this.ConnectionId < other.ConnectionId)
        {
            return -1;
        }
        else if (this.ConnectionId > other.ConnectionId)
        {
            return 1;
        }
        else
        {
            return 0;
        }
    }

    /// <summary>
    /// Releases one reference; an alias for <see cref="Dispose"/>.
    /// </summary>
    public void Close()
        => this.Dispose();

    internal bool TryClearBidirectionalConnection(ServerConnection expected)
        => ReferenceEquals(Interlocked.CompareExchange(ref this.bidirectionalConnection, null, expected), expected);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void IncrementOpenCount()
    {
        Interlocked.Increment(ref this.openCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int DecrementOpenCount()
    {
        return Interlocked.Decrement(ref this.openCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void SetOpenCount(int count)
    {
        Volatile.Write(ref this.openCount, count);
    }

    /// <summary>
    /// Opens the closed connection again. No packet is sent, because the first request opens the side of the peer.
    /// </summary>
    internal void OpenAgain()
    {// lock (this.clientConnections.SyncObject)
        this.openedAgainMics = Mics.FastSystem;
        this.PrepareOpeningKnocks();
        this.Authenticated = false;
        this.ChangeStateInternal(State.Open);

        if (Mics.FastSystem - this.ClosedMics > NetConstants.ConnectionClosedToDisposalMics / 2)
        {// The peer is going to release its side soon, so do not wait for the first request.
            this.SendOpeningKnock();
        }
    }

    /// <summary>
    /// Keeps the open connection from now on, because the application has connected again.
    /// </summary>
    internal void KeepOpen()
    {// lock (this.clientConnections.SyncObject)
        this.PrepareOpeningKnocks(); // The peer still counts from the last packet, and would close the connection earlier.
        this.UpdateLastEventMics();
    }

    /// <summary>
    /// Determines whether the application has opened the connection again after a closing that has ended a request.<br/>
    /// The peer sends a close frame for each side of a bidirectional connection, and both nodes can close a connection at the same time. So a frame can arrive when the application has already connected again. It ends no request that has not ended before.
    /// </summary>
    /// <param name="requestId">The last request that has ended with a closing of the peer, or 0.</param>
    /// <returns><see langword="true"/> if the closing does not concern the connection anymore.</returns>
    internal bool IsOpenedAgainAfter(uint requestId)
        => this.openedAgainMics != 0 &&
        Mics.FastSystem - this.openedAgainMics < NetConstants.ConnectionClosedToDisposalMics && // A later frame reports another closing, although no request has arrived at the peer in between.
        this.HasClosedSince(requestId);

    /// <summary>
    /// Tells the peer that <see cref="NetTerminal.Connect"/> has returned the connection again, as long as no request does it. This method is called every second.<br/>
    /// The peer keeps an idle connection, and its closed side after a closing, for a limited time only. A request that is sent later would not be answered, although the connection is open here.
    /// </summary>
    internal void SendOpeningKnock()
    {// lock (this.clientConnections.SyncObject): the knock must not follow the close frame of the next closing.
        var lastRequestId = this.LastRequestId;
        if (!this.IsOpen ||
            (lastRequestId != this.openingRequestId && this.SendCount != this.openingSendCount))
        {// It was closed again, or a request was sent, which opens the side of the peer. A request that is only created does not, for example a stream without data.
            Volatile.Write(ref this.openingKnocks, 0);
        }
        else if (this.openingKnocks > 0)
        {
            Volatile.Write(ref this.openingKnocks, this.openingKnocks - 1);
            this.SendKnockFrame(lastRequestId + TransmissionSequence.Step);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal override void UpdateLastEventMics()
    {
        var mics = Mics.FastSystem;
        this.LastEventMics = mics;
        this.BidirectionalConnection?.LastEventMics = mics;
    }

    internal override void OnStateChanged()
    {// Called while the non-reentrant connection lock is held, so token callbacks (including await continuations) must not run inline:
     // a continuation that disposes this connection would deadlock. The source is not disposed, because callbacks may still be pending
     // and CancellationToken must stay readable; it has no timer, so it holds no resources.
        if (this.CurrentState == State.Open)
        {// Reopen
            if (this.cts.IsCancellationRequested)
            {
                this.cts = new();
            }
        }
        else
        {// Closed or disposed
            if (this.Authenticated || this.openedAgainMics == 0)
            {// The peer has confirmed the connection with a packet, or with the handshake.
                this.ClosedMics = Mics.FastSystem;
            }

            _ = this.cts.CancelAsync();
        }
    }

    private void PrepareOpeningKnocks()
    {
        this.openingRequestId = this.LastRequestId;
        this.openingSendCount = this.SendCount;
        Volatile.Write(ref this.openingKnocks, MaxOpeningKnocks);
    }

    private NetResult NoTransmissionResult()
        => this.IsActive ? NetResult.NoTransmission : NetResult.Closed; // Tells why a transmission could not be created: the connection may have been closed in the meantime.

    private (NetResult Result, SendTransmission? SendTransmission) PrepareSendStream(long maxLength)
    {
        if (!this.IsActive)
        {
            return (NetResult.Closed, default);
        }

        if (!this.Agreement.CheckStreamLength(maxLength))
        {
            return new(NetResult.StreamLengthLimit, default);
        }

        var transmission = this.TryCreateSendTransmission();
        if (transmission is null)
        {
            return new(this.NoTransmissionResult(), default);
        }

        var result = transmission.SendStream(maxLength);
        if (result != NetResult.Success)
        {
            transmission.Dispose();
            return new(result, default);
        }

        return new(NetResult.Success, transmission);
    }
}
