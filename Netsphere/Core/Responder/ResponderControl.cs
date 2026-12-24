// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics.CodeAnalysis;
using Netsphere.Core;

namespace Netsphere.Responder;

/// <summary>
/// Registers and resolves responders by data identifier.
/// </summary>
public sealed class ResponderControl
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ResponderControl"/> class. Use <see cref="NetUnit.Responders"/> instead of creating an instance.
    /// </summary>
    public ResponderControl()
    {
    }

    private UInt64Hashtable<INetResponder> dataIdToResponder = new();

    /// <summary>
    /// Registers a handler for all connections. An existing handler with the same id is kept.
    /// </summary>
    /// <typeparam name="TResponder">The type of the handler.</typeparam>
    /// <param name="responder">The handler. One instance handles all requests, which can be concurrent.</param>
    public void Register<TResponder>(TResponder responder)
        where TResponder : INetResponder
        => this.dataIdToResponder.TryAdd(responder.DataId, responder);

    /// <summary>
    /// Gets the handler of a request.
    /// </summary>
    /// <param name="dataId">The id of the request.</param>
    /// <param name="responder">The handler.</param>
    /// <returns><see langword="true"/> if a handler is registered.</returns>
    public bool TryGet(ulong dataId, [MaybeNullWhen(false)] out INetResponder responder)
        => this.dataIdToResponder.TryGetValue(dataId, out responder);
}
