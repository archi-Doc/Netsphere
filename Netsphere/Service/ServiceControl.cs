// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics.CodeAnalysis;

namespace Netsphere.Service;

/// <summary>
/// Controls which services a client can call when it has connected. No service is enabled by default.
/// </summary>
public sealed class ServiceControl
{
    internal ServiceControl(NetsphereUnitContext context)
    {
        this.netServices = new();
        foreach (var x in context.NetServices)
        {// x.Key = NetService, x.Value.ImplementationType = NetObject
            if (StaticNetService.TryGetNetObjectInfo(x.Value.ObjectType, out var netObject))
            {
                var netServiceInfo = new NetServiceInfo(x.Key, netObject);
                this.netServices.TryAdd(x.Key, netServiceInfo);
            }
        }
    }

    #region FieldAndProperty

    private readonly Lock lockObject = new();
    private readonly Dictionary<Type, NetServiceInfo> netServices; // NetService -> NetServiceInfo
    private readonly Dictionary<Type, NetServiceInfo> enabledServices = new(); // NetService -> NetServiceInfo
    private NetServiceItem[]? cachedArray;

    #endregion

    /// <summary>
    /// Enables a registered service for connections that are established from now on. No service is enabled by default, so a server calls this method for each service before clients connect.
    /// </summary>
    /// <typeparam name="TNetService">The service interface.</typeparam>
    /// <exception cref="InvalidOperationException">The service is not registered.</exception>
    /// <remarks>Its implementation must be registered (see <see cref="INetsphereUnitContext"/>). To change the services of a single connection, use <see cref="ServerConnectionContext"/>.</remarks>
    public void EnableNetService<TNetService>()
        where TNetService : class, INetService
    {
        using (this.lockObject.EnterScope())
        {
            if (!this.netServices.TryGetValue(typeof(TNetService), out var netServiceInfo))
            {
                throw new InvalidOperationException("The specified NetService type is not registered.");
            }

            this.enabledServices.TryAdd(typeof(TNetService), netServiceInfo);
            this.ResetServiceArray();
        }
    }

    /// <summary>
    /// Disables a service for connections that are established from now on. A connection can still enable it, for example after authentication.
    /// </summary>
    /// <typeparam name="TNetService">The service interface.</typeparam>
    /// <returns><see langword="true"/> if the service was enabled.</returns>
    public bool DisableService<TNetService>()
        where TNetService : class, INetService
    {
        bool result;
        using (this.lockObject.EnterScope())
        {
            result = this.enabledServices.Remove(typeof(TNetService));
            this.ResetServiceArray();
        }

        return result;
    }

    internal bool TryGetNetServiceInfo(Type serviceType, [MaybeNullWhen(false)] out NetServiceInfo netServiceInfo)
    {
        return this.netServices.TryGetValue(serviceType, out netServiceInfo);
    }

    internal NetServiceItem[] GetServiceArray()
    {
        var array = this.cachedArray;
        if (array is null)
        {
            using (this.lockObject.EnterScope())
            {
                array = new NetServiceItem[this.enabledServices.Count];
                var i = 0;
                foreach (var x in this.enabledServices.Values)
                {
                    array[i++] = new(x);
                }

                this.cachedArray = array;
            }
        }

        var newArray = new NetServiceItem[array.Length];
        Array.Copy(array, newArray, array.Length);
        return newArray;
    }

    private void ResetServiceArray()
        => this.cachedArray = default;
}
