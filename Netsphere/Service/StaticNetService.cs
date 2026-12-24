// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Netsphere;

#pragma warning disable SA1401 // Fields should be private

/// <summary>
/// Stores generated service metadata and creates client proxies.
/// </summary>
public static class StaticNetService
{
    /// <summary>
    /// Creates a client proxy.
    /// </summary>
    /// <param name="clientConnection">The connection that the proxy uses.</param>
    /// <returns>The proxy.</returns>
    public delegate INetService FrontendFactoryDelegate(ClientConnection clientConnection);

    internal static ThreadSafeTypeKeyHashtable<NetServiceInfo> ServiceInfoTable = new();
    private static readonly ConcurrentDictionary<Type, uint> ServiceIds = new();
    private static ThreadSafeTypeKeyHashtable<NetObjectInfo> objectInfoTable = new();

    /// <summary>
    /// Gets the id of a service.
    /// </summary>
    /// <typeparam name="TService">The service interface.</typeparam>
    /// <returns>The id.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint GetServiceId<TService>()
        => DelegateCache<TService>.ServiceId;

    /// <summary>
    /// Gets the id of a service.
    /// </summary>
    /// <param name="serviceType">The service interface.</param>
    /// <returns><see cref="NetServiceAttribute.ServiceId"/>, or a hash of the full name of the interface if it is zero.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint GetServiceId(Type serviceType)
        => ServiceIds.GetOrAdd(serviceType, static type =>
        {
            if (type.GetCustomAttribute<NetServiceAttribute>(inherit: false) is { ServiceId: not 0 } attribute)
            {
                return attribute.ServiceId;
            }

            // The generator names nested contracts with dots, while reflection uses '+'.
            return (uint)Arc.Crypto.FarmHash.Hash64((type.FullName ?? string.Empty).Replace('+', '.'));
        });

    /// <summary>
    /// Registers the factory of a client proxy. Generated code uses this method.
    /// </summary>
    /// <typeparam name="TService">The service interface.</typeparam>
    /// <param name="factoryDelegate">The factory.</param>
    public static void SetFrontendFactory<TService>(FrontendFactoryDelegate factoryDelegate)
        where TService : INetService
    {
        DelegateCache<TService>.FactoryDelegate = factoryDelegate;
    }

    /// <summary>
    /// Creates a client proxy. Applications use <see cref="ClientConnection.GetService{TService}"/>.
    /// </summary>
    /// <typeparam name="TNetService">The service interface.</typeparam>
    /// <param name="clientConnection">The connection that the proxy uses.</param>
    /// <returns>The proxy.</returns>
    /// <exception cref="InvalidOperationException">No proxy was generated for the interface. Check that it has <see cref="NetServiceAttribute"/> and that the source generator runs in its project.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TNetService CreateFrontend<TNetService>(ClientConnection clientConnection)
        where TNetService : INetService
    {
        var factoryDelegate = DelegateCache<TNetService>.FactoryDelegate;
        if (factoryDelegate is not null && factoryDelegate(clientConnection) is TNetService service)
        {
            return service;
        }

        throw new InvalidOperationException($"Could not create a frontend instance of NetService '{typeof(TNetService).ToString()}'.");
    }

    /// <summary>
    /// Registers a class that implements services. Generated code uses this method.
    /// </summary>
    /// <param name="objectType">The class.</param>
    /// <param name="factory">Creates the object, or <see langword="null"/> if the class has no parameterless constructor.</param>
    /// <returns>The new or the existing registration.</returns>
    public static NetObjectInfo GetOrAddNetObjectInfo(Type objectType, Func<object>? factory)
        => objectInfoTable.GetOrAdd(objectType, x =>
        {
            return new(objectType, factory);
        });

    /// <summary>
    /// Gets the registration of a class that implements services.
    /// </summary>
    /// <param name="objectType">The class.</param>
    /// <param name="netObjectInfo">The registration.</param>
    /// <returns><see langword="true"/> if the class is registered.</returns>
    public static bool TryGetNetObjectInfo(Type objectType, [MaybeNullWhen(false)] out NetObjectInfo netObjectInfo)
        => objectInfoTable.TryGetValue(objectType, out netObjectInfo);

    /// <summary>
    /// Associates a service with its implementation for the whole process. Applications use <see cref="INetsphereUnitContext.AddNetService{TNetService, TNetObject}()"/> instead.
    /// </summary>
    /// <typeparam name="TNetService">The service interface.</typeparam>
    /// <typeparam name="TNetObject">The class that implements the service.</typeparam>
    /// <returns><see langword="false"/> if the class is not registered or the service already has an implementation.</returns>
    public static bool AddNetService<TNetService, TNetObject>()
        where TNetService : class, INetService
        where TNetObject : class, TNetService
    {
        if (!objectInfoTable.TryGetValue(typeof(TNetObject), out var netObjectInfo))
        {
            return false;
        }

        return ServiceInfoTable.TryAdd(typeof(TNetService), serviceType => new(serviceType, netObjectInfo));
    }

    private static class DelegateCache<T>
    {
        internal static readonly uint ServiceId = GetServiceId(typeof(T));

        internal static FrontendFactoryDelegate? FactoryDelegate;
#pragma warning restore SA1401 // Fields should be private

        static DelegateCache()
        {
        }
    }
}
