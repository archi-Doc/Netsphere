// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics.CodeAnalysis;

namespace Netsphere;

/// <summary>
/// Stores a network object type, its factory, and generated method dispatchers.
/// </summary>
public record class NetObjectInfo
{
    /// <summary>
    /// Initializes a new instance of the <see cref="NetObjectInfo"/> class. Generated code creates it.
    /// </summary>
    /// <param name="objectType">The class that implements the services.</param>
    /// <param name="objectFactory">Creates the object, or <see langword="null"/> if the class has no parameterless constructor.</param>
    public NetObjectInfo(Type objectType, Func<object>? objectFactory)
    {
        this.ObjectType = objectType;
        this.ObjectFactory = objectFactory;
    }

    /// <summary>
    /// Adds a method. Generated code uses this method.
    /// </summary>
    /// <param name="serviceMethod">The method.</param>
    public void AddMethod(ServiceMethod serviceMethod)
        => this.serviceMethods.TryAdd(serviceMethod.Id, serviceMethod);

    /// <summary>
    /// Gets a method.
    /// </summary>
    /// <param name="id">The id of the method, which includes the id of the service.</param>
    /// <param name="serviceMethod">The method.</param>
    /// <returns><see langword="true"/> if the method exists.</returns>
    public bool TryGetMethod(ulong id, [MaybeNullWhen(false)] out ServiceMethod serviceMethod)
        => this.serviceMethods.TryGetValue(id, out serviceMethod);

    /// <summary>
    /// Gets the class that implements the services.
    /// </summary>
    public Type ObjectType { get; }

    /// <summary>
    /// Gets the function that creates the object if it is not available from the service provider.
    /// </summary>
    public Func<object>? ObjectFactory { get; }

    private UInt64Hashtable<ServiceMethod> serviceMethods = new();
}
