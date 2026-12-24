// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere;

/// <summary>
/// Associates an RPC method identifier with its invocation delegate.
/// </summary>
public record class ServiceMethod
{
    /// <summary>
    /// Deserializes the arguments, calls a service method, and serializes the result.
    /// </summary>
    /// <param name="instance">The service object.</param>
    /// <param name="transmissionContext">The context of the request.</param>
    /// <returns>A task that completes when the method has completed.</returns>
    public delegate Task ServiceDelegate(object instance, TransmissionContext transmissionContext);

    /// <summary>
    /// Initializes a new instance of the <see cref="ServiceMethod"/> class. Generated code creates it.
    /// </summary>
    /// <param name="id">The id of the method, which includes the id of the service.</param>
    /// <param name="invoke">Calls the method.</param>
    public ServiceMethod(ulong id, ServiceDelegate invoke)
    {// Id = ServiceId + MethodId
        this.Id = id;
        this.Invoke = invoke;
    }

    /// <summary>
    /// Gets the id of the method, which includes the id of the service.
    /// </summary>
    public ulong Id { get; }

    /// <summary>
    /// Gets the function that calls the method.
    /// </summary>
    public ServiceDelegate Invoke { get; }
}
