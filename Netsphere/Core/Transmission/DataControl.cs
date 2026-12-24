// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Core;

/// <summary>
/// Identifies valid stream data, completion, cancellation, or an initial state.
/// </summary>
public enum DataControl : ushort
{
    /// <summary>
    /// The data has not been received yet.
    /// </summary>
    Initial,

    /// <summary>
    /// The packet carries stream data.
    /// </summary>
    Valid,

    /// <summary>
    /// The packet ends the stream.
    /// </summary>
    Complete,

    /// <summary>
    /// The sender canceled the stream.
    /// </summary>
    Cancel,
}
