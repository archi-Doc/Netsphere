// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Stats;

/// <summary>
/// Identifies the outcome of a connection attempt for node statistics.
/// </summary>
public enum ConnectionResult
{
    /// <summary>
    /// The node answered.
    /// </summary>
    Success,

    /// <summary>
    /// The node did not answer.
    /// </summary>
    Failure,
}
