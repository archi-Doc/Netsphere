// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Core;

/// <summary>
/// Identifies the block or stream mode encoded in a first-gene frame.
/// </summary>
public enum TransmissionMode : ushort
{
    /// <summary>
    /// A block.
    /// </summary>
    Block,

    /// <summary>
    /// A stream.
    /// </summary>
    Stream,
}
