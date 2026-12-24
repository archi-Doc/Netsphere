// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere;

/// <summary>
/// Marks a class that implements one or more network services.
/// </summary>
/// <remarks>
/// The class must be public or internal, and must not be generic. An assembly can contain only one implementation of each service.<br/>
/// The source generator registers the class. The server then enables each service with <see cref="Netsphere.Service.ServiceControl.EnableNetService{TNetService}"/>.<br/>
/// One object is created for each connection, and its methods can run concurrently. Constructor parameters are injected by the service provider.<br/>
/// Implement <see cref="INetObject"/> to release resources when the connection has ended.
/// </remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class NetObjectAttribute : Attribute
{
    /*/// <summary>
    /// Gets or sets a value indicating whether this object should be enabled by default (default is <see langword="true"/>).
    /// </summary>
    public bool EnableByDefault { get; set; } = true;*/

    /// <summary>
    /// Initializes a new instance of the <see cref="NetObjectAttribute"/> class.
    /// </summary>
    public NetObjectAttribute()
    {
    }
}
