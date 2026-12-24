// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere;

/// <summary>
/// Associates a network service interface with its implementation metadata.
/// </summary>
public record class NetServiceInfo
{
    /// <summary>
    /// Initializes a new instance of the <see cref="NetServiceInfo"/> class.
    /// </summary>
    /// <param name="serviceType">The service interface.</param>
    /// <param name="netObjectInfo">The class that implements the service.</param>
    public NetServiceInfo(Type serviceType, NetObjectInfo netObjectInfo)
    {
        this.ServiceId = StaticNetService.GetServiceId(serviceType);
        this.ServiceType = serviceType;
        this.NetObjectInfo = netObjectInfo;
    }

    /// <summary>
    /// Gets the id of the service.
    /// </summary>
    public uint ServiceId { get; }

    /// <summary>
    /// Gets the service interface.
    /// </summary>
    public Type ServiceType { get; }

    /// <summary>
    /// Gets the class that implements the service.
    /// </summary>
    public NetObjectInfo NetObjectInfo { get; }
}
