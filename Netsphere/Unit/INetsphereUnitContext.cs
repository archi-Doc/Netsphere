// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere;

/// <summary>
/// Registers the implementations of network services while the unit is configured.
/// </summary>
/// <remarks>
/// Classes marked with <see cref="NetObjectAttribute"/> are registered automatically if their assembly is loaded when the unit is built.
/// Register a class explicitly if its assembly is not loaded yet, if several assemblies implement the service, or to create the object with a factory.
/// </remarks>
public interface INetsphereUnitContext
{
    /// <summary>
    /// Registers the implementation of a service. An object is created for each connection.
    /// </summary>
    /// <typeparam name="TNetService">The service interface.</typeparam>
    /// <typeparam name="TNetObject">The class that implements the service. It must be marked with <see cref="NetObjectAttribute"/>.</typeparam>
    void AddNetService<TNetService, TNetObject>()
        where TNetService : class, INetService
        where TNetObject : class, TNetService;

    /// <summary>
    /// Registers the implementation of a service with a factory, which is called for each connection. Return the same object to share it between connections.
    /// </summary>
    /// <typeparam name="TNetService">The service interface.</typeparam>
    /// <typeparam name="TNetObject">The class that implements the service. It must be marked with <see cref="NetObjectAttribute"/>.</typeparam>
    /// <param name="factory">
    /// A factory function that takes an <see cref="IServiceProvider"/> and returns an instance of <typeparamref name="TNetObject"/>.
    /// </param>
    void AddNetService<TNetService, TNetObject>(Func<IServiceProvider, TNetObject> factory)
        where TNetService : class, INetService
        where TNetObject : class, TNetService;
}
