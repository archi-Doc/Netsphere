// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere.Crypto;

namespace Netsphere.Internal;

/// <summary>
/// Exposes client transport operations used by generated RPC code.
/// </summary>
public interface IClientConnectionInternal
{
    /// <summary>
    /// Calls a service method and receives its serialized response.
    /// </summary>
    /// <param name="data">The serialized arguments. The caller keeps the ownership.</param>
    /// <param name="dataId">The id of the service method.</param>
    /// <param name="cancellationToken">Stops the local wait.</param>
    /// <returns>The transport result, the result of the method as the data id, and the response, which the caller must return.</returns>
    Task<(NetResult Result, ulong DataId, BytePool.RentedMemory Value)> RpcSendAndReceive(BytePool.RentedMemory data, ulong dataId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Calls a service method and passes the response to a channel.
    /// </summary>
    /// <param name="data">The serialized arguments. The caller keeps the ownership.</param>
    /// <param name="dataId">The id of the service method.</param>
    /// <param name="channel">The channel that receives the response or the failure.</param>
    void RpcSendAndReceive2(BytePool.RentedMemory data, ulong dataId, IResponseChannelInternal channel);

    /// <summary>
    /// Calls a service method that responds with a stream.
    /// </summary>
    /// <param name="data">The serialized arguments. The caller keeps the ownership.</param>
    /// <param name="dataId">The id of the service method.</param>
    /// <param name="cancellationToken">Stops the local wait.</param>
    /// <returns>The result, and the stream if successful.</returns>
    Task<(NetResult Result, ReceiveStream? Stream)> RpcSendAndReceiveStream(BytePool.RentedMemory data, ulong dataId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Asks the server to accept higher limits and applies them on success.
    /// </summary>
    /// <param name="dataId">The id of the service method.</param>
    /// <param name="a1">The signed agreement.</param>
    /// <returns>The result of the service method.</returns>
    Task<NetResult> UpdateAgreement(ulong dataId, CertificateToken<ConnectionAgreement> a1);

    /// <summary>
    /// Prepares the server side of this connection, asks the server to call back, and applies the agreement on success.
    /// </summary>
    /// <param name="dataId">The id of the service method.</param>
    /// <param name="a1">The signed agreement, or <see langword="null"/>.</param>
    /// <returns>The result of the service method.</returns>
    Task<NetResult> ConnectBidirectionally(ulong dataId, CertificateToken<ConnectionAgreement>? a1);
}
