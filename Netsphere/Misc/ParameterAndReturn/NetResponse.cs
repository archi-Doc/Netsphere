// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere;

/// <summary>
/// Contains a transport result and an optional pooled response buffer.
/// </summary>
/// <remarks>Call <see cref="Return"/> exactly once after consuming the buffer. Copying this value does not acquire another lease; do not use any copy after returning it.</remarks>
public readonly record struct NetResponse
{
    /// <summary>
    /// Initializes a new instance of the <see cref="NetResponse"/> struct.
    /// </summary>
    /// <param name="result">The result.</param>
    /// <param name="dataId">The data id of the response.</param>
    /// <param name="additional">An additional value.</param>
    /// <param name="received">The payload, whose ownership is transferred to this instance.</param>
    public NetResponse(NetResult result, ulong dataId, long additional, BytePool.RentedMemory received)
    {
        this.Result = result;
        this.DataId = dataId;
        this.Received = received;
        this.Additional = additional;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="NetResponse"/> struct without a payload.
    /// </summary>
    /// <param name="result">The result.</param>
    public NetResponse(NetResult result)
    {
        this.Result = result;
    }

    /// <summary>
    /// Gets a value indicating whether the result is not <see cref="NetResult.Success"/>.
    /// </summary>
    public bool IsFailure => this.Result != NetResult.Success;

    /// <summary>
    /// Gets a value indicating whether the result is <see cref="NetResult.Success"/>.
    /// </summary>
    public bool IsSuccess => this.Result == NetResult.Success;

    /// <summary>
    /// Returns the payload to the pool.
    /// </summary>
    public void Return() => this.Received.Return();

    /// <summary>
    /// The result.
    /// </summary>
    public readonly NetResult Result;

    /// <summary>
    /// The data id of the response.
    /// </summary>
    public readonly ulong DataId;

    /// <summary>
    /// An additional value: the round-trip time in microseconds for a packet, or the maximum length for a stream.
    /// </summary>
    public readonly long Additional; // ElapsedMics, MaxStreamLength

    /// <summary>
    /// The payload. It is valid until <see cref="Return"/> is called.
    /// </summary>
    public readonly BytePool.RentedMemory Received;
}
