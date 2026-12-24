// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere;

/// <summary>
/// Accepts arguments configured by a service filter attribute.
/// </summary>
public interface IServiceFilterBase
{
    /// <summary>
    /// Receives <see cref="NetServiceFilterAttribute{TFilter}.Arguments"/>. It is called before each invocation of the filter if arguments are specified.
    /// </summary>
    /// <param name="args">The arguments.</param>
    public void SetArguments(object[] args)
    {
    }
}

/// <summary>
/// Intercepts network service calls, including ResponseChannel handlers.
/// </summary>
/// <remarks>Await the continuation before accessing the response. DI-provided instances may serve concurrent requests.</remarks>
public interface IServiceFilter : IServiceFilterBase
{
    /// <summary>
    /// Handles a call. Await <c>invoker(context)</c> to continue with the next filter or the service method.
    /// </summary>
    /// <param name="context">The context of the call. Before the continuation it holds the request; after the continuation it holds the response.</param>
    /// <param name="invoker">The continuation. To reject the call, do not invoke it and set <see cref="TransmissionContext.Result"/> instead.</param>
    /// <returns>A task that completes when the call has been handled.</returns>
    public Task Invoke(TransmissionContext context, Func<TransmissionContext, Task> invoker);
}

// Currently disabled.
/*public interface IServiceFilterSync : IServiceFilterBase
{
    public void Invoke(CallContext context, Action<CallContext> invoker);
}*/

// Currently disabled.
/*public interface IServiceFilter<TCallContext> : IServiceFilterBase
    where TCallContext : CallContext
{
    public Task Invoke(TCallContext context, Func<TCallContext, Task> invoker);
}*/
