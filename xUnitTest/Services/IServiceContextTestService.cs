// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere;
using Netsphere.Core;
using Netsphere.Crypto;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// Reports what the context of a call and the stream of the client tell a service.
/// </summary>
[NetService]
public interface IServiceContextTestService : INetService
{
    Task<bool> IsAuthenticated();

    Task<bool> IsAuthenticatedWith(SignaturePublicKey publicKey);

    /// <summary>
    /// Tries to respond before the end of the stream has been read, and then reads it.
    /// </summary>
    /// <param name="maxLength">The maximum length of the stream.</param>
    /// <returns>The stream. Its response is the maximum length, or a negative value if the service saw something wrong.</returns>
    Task<SendStreamAndReceive<long>?> RespondTooEarly(long maxLength);
}

[NetObject]
public class ServiceContextTestService : IServiceContextTestService
{
    public Task<bool> IsAuthenticated()
        => Task.FromResult(TransmissionContext.Current.IsAuthenticated);

    public Task<bool> IsAuthenticatedWith(SignaturePublicKey publicKey)
        => Task.FromResult(TransmissionContext.Current.AuthenticationTokenEquals(publicKey));

    public async Task<SendStreamAndReceive<long>?> RespondTooEarly(long maxLength)
    {
        var stream = TransmissionContext.Current.GetReceiveStream<long>();
        var early = stream.SendAndDispose(-1);
        var dataId = stream.DataId;
        var result = await NetHelper.ReceiveStreamToStream(stream, Stream.Null);
        stream.SendAndDispose(
            early != NetResult.InvalidOperation ? -2 :
            dataId != TransmissionContext.Current.DataId ? -3 :
            result != NetResult.Success ? -4 :
            stream.MaxStreamLength);
        return default;
    }
}

[NetService]
public interface IUncreatableTestService : INetService
{
    Task<NetResultAndValue<int>> Get();
}

/// <summary>
/// Neither the service provider nor the library can create this service, because nothing provides the argument.
/// </summary>
/// <param name="value">The argument.</param>
[NetObject]
public class UncreatableTestService(int value) : IUncreatableTestService
{
    public Task<NetResultAndValue<int>> Get()
        => Task.FromResult(new NetResultAndValue<int>(value));
}
