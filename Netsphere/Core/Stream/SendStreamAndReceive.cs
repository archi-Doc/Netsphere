// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere.Core;

namespace Netsphere;

/// <summary>
/// Sends a stream to a service method and receives its response.
/// </summary>
/// <typeparam name="TReceive">The type of the response.</typeparam>
/// <remarks>Await each <see cref="SendStreamBase.Send"/>, stop after a failure, and finish with <see cref="CompleteSendAndReceive"/>, or with <see cref="SendStreamBase.Cancel"/> to discard the stream.</remarks>
public class SendStreamAndReceive<TReceive> : SendStreamBase
{
    internal SendStreamAndReceive(SendTransmission sendTransmission, long maxLength, ulong dataId)
        : base(sendTransmission, maxLength, dataId)
    {
    }

    /// <summary>
    /// Ends the stream and waits for the response of the service method.
    /// </summary>
    /// <param name="cancellationToken">Stops the local wait. Data that has been queued is still delivered.</param>
    /// <returns>The result and the response.</returns>
    public Task<NetResultAndValue<TReceive>> CompleteSendAndReceive(CancellationToken cancellationToken = default)
        => this.InternalComplete<TReceive>(cancellationToken);
}
