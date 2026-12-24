// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere;

/// <summary>
/// Applies a filter to all methods of a <see cref="NetObjectAttribute"/> class, or to a single method.
/// </summary>
/// <typeparam name="TFilter">The filter.</typeparam>
/// <remarks>A filter with an accessible parameterless constructor is created for each call. Another filter is taken from the service provider, where the application must register it.</remarks>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = true, AllowMultiple = true)]
public class NetServiceFilterAttribute<TFilter> : Attribute
    where TFilter : IServiceFilter
{
    /// <summary>
    /// Gets or sets the execution order. Lower values run first across class and method filters.
    /// </summary>
    public int Order { get; set; } = int.MaxValue;

    /// <summary>
    /// Gets or sets the arguments passed to <see cref="IServiceFilterBase.SetArguments(object[])"/>.
    /// </summary>
    public object[] Arguments { get; set; } = Array.Empty<object>();

    /// <summary>
    /// Initializes a new instance of the <see cref="NetServiceFilterAttribute{TFilter}"/> class.
    /// </summary>
    public NetServiceFilterAttribute()
    {
    }
}
