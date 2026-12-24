// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Core;

/// <summary>
/// Handles block requests, which are identified by a number instead of a service method. Derive from <see cref="SyncResponder{TSend, TReceive}"/> or <see cref="AsyncResponder{TSend, TReceive}"/>, and register it with <see cref="NetUnit.Responders"/>.
/// </summary>
public interface INetResponder
{
    /// <summary>
    /// Gets the id of the handled requests. Block requests use <see cref="NetHelper.GetDataId{TSend, TReceive}"/> unless the client specifies an id.
    /// </summary>
    ulong DataId { get; }

    /// <summary>
    /// Handles a request. It is called on the receive thread and must not block.
    /// </summary>
    /// <param name="transmissionContext">The context of the request. Return the request buffer with <see cref="TransmissionContext.Return"/>, and send one response, for example with <see cref="TransmissionContext.SendAndForget{TSend}(TSend, ulong)"/>.</param>
    void Respond(TransmissionContext transmissionContext);
}
