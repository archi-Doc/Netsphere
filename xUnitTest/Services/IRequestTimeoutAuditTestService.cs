// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere;

namespace xUnitTest.NetsphereTest;

[NetService]
public interface IRequestTimeoutAuditTestService : INetService
{
    /// <summary>
    /// Receives a stream, but starts to read it only after a delay.
    /// </summary>
    /// <param name="delayMilliseconds">The time before the first read.</param>
    /// <param name="maxLength">The maximum length of the stream.</param>
    /// <returns>The stream to send.</returns>
    Task<SendStreamAndReceive<NetResult>?> PutSlow(int delayMilliseconds, long maxLength);
}

[NetObject]
public class RequestTimeoutAuditTestService : IRequestTimeoutAuditTestService
{
    public async Task<SendStreamAndReceive<NetResult>?> PutSlow(int delayMilliseconds, long maxLength)
    {
        var context = TransmissionContext.Current;
        var stream = context.GetReceiveStream();
        await Task.Delay(delayMilliseconds);
        context.Result = await NetHelper.ReceiveStreamToStream(stream, Stream.Null);
        return default;
    }
}
