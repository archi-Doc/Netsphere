// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere;

/// <summary>
/// Marks an interface as a network service, for which the source generator creates a client proxy and a server dispatcher.
/// </summary>
/// <remarks>The interface must inherit <see cref="INetService"/>, whose documentation describes the supported methods.</remarks>
/// <example>
/// <code>
/// [NetService]
/// public interface ITestService : INetService
/// {
///     Task&lt;NetResultAndValue&lt;int&gt;&gt; Sum(int x, int y);
/// }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Interface, AllowMultiple = false, Inherited = false)]
public sealed class NetServiceAttribute : Attribute
{
    /// <summary>
    /// Gets or sets the id of the service, which must be unique and the same on both nodes. Zero, the default, derives it from the full name of the interface.
    /// </summary>
    public uint ServiceId { get; set; } = 0;

    /// <summary>
    /// Initializes a new instance of the <see cref="NetServiceAttribute"/> class.
    /// </summary>
    /// <param name="serviceId">A fixed id, or zero to derive it from the full name of the interface. A fixed id resolves a conflict between two interfaces. The ids of the methods still depend on the full names of the interface, the method, and the parameter types.</param>
    public NetServiceAttribute(uint serviceId = 0)
    {
        this.ServiceId = serviceId;
    }
}
