// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere.Core;

namespace Netsphere;

/// <summary>
/// Sends a stream. A client gets it from a service method, and a server from <see cref="TransmissionContext.GetSendStream"/>.
/// </summary>
/// <remarks>Await each <see cref="SendStreamBase.Send"/>, stop after a failure, and finish with <see cref="Complete"/>, or with <see cref="SendStreamBase.Cancel"/> to discard the stream.</remarks>
/// <example>
/// <code>
/// var stream = await service.Upload("name", data.Length); // Task&lt;SendStream?&gt; Upload(string name, long maxLength)
/// if (stream is not null)
/// {
///     var result = await stream.Send(data);
///     if (result == NetResult.Success)
///     {
///         result = await stream.Complete(); // The result of the service method.
///     }
/// }
/// </code>
/// </example>
public class SendStream : SendStreamBase
{
    internal SendStream(SendTransmission sendTransmission, long maxLength, ulong dataId)
        : base(sendTransmission, maxLength, dataId)
    {
    }

    /// <summary>
    /// Ends the stream and waits for the peer.
    /// </summary>
    /// <param name="cancellationToken">Stops the local wait. Data that has been queued is still delivered.</param>
    /// <returns>On the client side, the result of the service method. On the server side, <see cref="NetResult.Success"/> after the client acknowledged all data.</returns>
    public async Task<NetResult> Complete(CancellationToken cancellationToken = default)
    {
        var resultAndValue = await this.InternalComplete<NetResult>(cancellationToken).ConfigureAwait(false);
        if (resultAndValue.IsFailure)
        {
            return resultAndValue.Result;
        }
        else
        {
            return resultAndValue.Value;
        }
    }
}
