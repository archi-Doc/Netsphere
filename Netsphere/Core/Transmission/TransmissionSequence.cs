// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Runtime.CompilerServices;

namespace Netsphere.Core;

/// <summary>
/// The ids of the transmissions that one side of a connection creates. They are a sequence with a random start, so two ids tell which transmission was created first.<br/>
/// The id 0 is not used: it stands for no transmission, which is neither before nor after another one.
/// </summary>
internal static class TransmissionSequence
{
    /// <summary>
    /// The difference between an id and the next one.
    /// </summary>
    public const uint Step = 0x9E3779B1; // Odd: every id is used before one repeats. Large: an id plus ConnectionTerminal.ReceiveTransmissionGap is not another id in use.

    private const uint StepInverse = 0x0E8B2F51; // Step * StepInverse = 1 (modulo 2^32): the difference of two ids multiplied by it is the number of transmissions from one to the other.
    private const uint MaxDistance = 1 << 16; // Ids that are further apart belong to different sequences: a connection that is created again from its opposite side starts a new one.

    /// <summary>
    /// Determines whether a transmission was created after another one of the same sequence.
    /// </summary>
    /// <param name="transmissionId">The id of the transmission.</param>
    /// <param name="other">The id of the other transmission.</param>
    /// <returns><see langword="true"/> if it was created later. <see langword="false"/> if it is the same or an earlier one, or if the ids do not belong to one sequence.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsAfter(uint transmissionId, uint other)
        => transmissionId != 0 && other != 0 && ((transmissionId - other) * StepInverse) - 1 < MaxDistance;

    /// <summary>
    /// Determines whether a transmission is another one of the same sequence, or was created before it.
    /// </summary>
    /// <param name="transmissionId">The id of the transmission.</param>
    /// <param name="other">The id of the other transmission.</param>
    /// <returns><see langword="true"/> if it is the same or an earlier one. <see langword="false"/> if it was created later, or if the ids do not belong to one sequence.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsUpTo(uint transmissionId, uint other)
        => transmissionId != 0 && other != 0 && (other - transmissionId) * StepInverse < MaxDistance;
}
