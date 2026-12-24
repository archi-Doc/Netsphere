// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere.Core;

namespace Netsphere.Responder;

/// <summary>
/// Echoes a received memory block.
/// </summary>
public class MemoryResponder : SyncResponder<Memory<byte>, Memory<byte>>
{
    /// <summary>
    /// A shared instance.
    /// </summary>
    public static readonly INetResponder Instance = new MemoryResponder();

    /// <inheritdoc/>
    public override NetResultAndValue<Memory<byte>> RespondSync(Memory<byte> value)
        => new(NetResult.Success, value);
}
