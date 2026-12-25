// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere;

/// <summary>
/// Represents the result of a network operation. <see cref="Success"/> and <see cref="Completed"/> are successes (<c>result.IsSuccess</c>).
/// </summary>
public enum NetResult : byte
{
    /// <summary>
    /// The operation succeeded.
    /// </summary>
    Success,

    /// <summary>
    /// The end of a stream was reached. This is a success; the data returned together with this result is valid.
    /// </summary>
    Completed,

    /// <summary>
    /// The service method threw an exception, or an unexpected error occurred.
    /// </summary>
    UnknownError,

    /// <summary>
    /// No response arrived in time. The server may still have executed the request.
    /// </summary>
    Timeout,

    /// <summary>
    /// The operation was canceled by its cancellation token or by the peer.
    /// </summary>
    Canceled,

    /// <summary>
    /// The connection or the terminal is closed. Connect again. If it was closed while the request was in progress, the server may have executed the request.
    /// </summary>
    Closed,

    /// <summary>
    /// The peer refused the request. The library does not use this value; it is available for service methods.
    /// </summary>
    Refused,

    /// <summary>
    /// The data is not valid, for example a token whose signature could not be verified.
    /// </summary>
    InvalidData,

    /// <summary>
    /// The operation is not allowed in the current state, for example sending on a completed stream.
    /// </summary>
    InvalidOperation,

    /// <summary>
    /// The address has no endpoint that can be used.
    /// </summary>
    InvalidEndpoint,

    /// <summary>
    /// The circuit does not have the required number of relays, or the target relay does not exist.
    /// </summary>
    InvalidRelay,

    /// <summary>
    /// The value to send could not be serialized.
    /// </summary>
    SerializationFailed,

    /// <summary>
    /// The received data could not be deserialized. Check that both sides use the same types.
    /// </summary>
    DeserializationFailed,

    /// <summary>
    /// The data is larger than <see cref="ConnectionAgreement.MaxBlockSize"/>.
    /// </summary>
    BlockSizeLimit,

    /// <summary>
    /// The stream is longer than <see cref="ConnectionAgreement.MaxStreamLength"/> or than its declared maximum length.
    /// </summary>
    StreamLengthLimit,

    /// <summary>
    /// This computer has no network for the required address family.
    /// </summary>
    NoNetwork,

    /// <summary>
    /// The service is not registered or not enabled on the connection, or the method does not exist.
    /// </summary>
    NoNetService,

    /// <summary>
    /// All transmissions of the connection are in use. Wait for other requests, or increase <see cref="ConnectionAgreement.MaxTransmissions"/>.
    /// </summary>
    NoTransmission,

    /// <summary>
    /// The response has not been received yet.
    /// </summary>
    NotReceived,

    /// <summary>
    /// The client has not been authenticated.
    /// </summary>
    NotAuthenticated,

    /// <summary>
    /// The requested item does not exist. The library does not use this value; it is available for service methods.
    /// </summary>
    NotFound,
}

#pragma warning disable SA1101 // Prefix local calls with this

/// <summary>
/// Provides checks for transport result categories.
/// </summary>
public static class NetResultExtensions
{
    extension(NetResult result)
    {
        /// <summary>
        /// Gets a value indicating whether the result is <see cref="NetResult.Success"/> or <see cref="NetResult.Completed"/>.
        /// </summary>
        public bool IsSuccess => (result == NetResult.Success) || (result == NetResult.Completed);

        /// <summary>
        /// Gets a value indicating whether the result is neither <see cref="NetResult.Success"/> nor <see cref="NetResult.Completed"/>.
        /// </summary>
        public bool IsFailure => (result != NetResult.Success) && (result != NetResult.Completed);
    }
}

#pragma warning restore SA1101 // Prefix local calls with this
