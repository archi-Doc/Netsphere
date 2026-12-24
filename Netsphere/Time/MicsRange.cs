// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere;

/// <summary>
/// Represents an inclusive range of microsecond timestamps.
/// </summary>
public readonly record struct MicsRange
{
    /// <summary>
    /// Determines whether a time is within a range. Both bounds are included.
    /// </summary>
    /// <param name="targetMics">The time.</param>
    /// <param name="lowerBoundMics">The lower bound.</param>
    /// <param name="upperBoundMics">The upper bound.</param>
    /// <returns><see langword="true"/> if the time is within the range.</returns>
    public static bool IsWithin(long targetMics, long lowerBoundMics, long upperBoundMics)
        => lowerBoundMics <= targetMics && targetMics <= upperBoundMics;

    /// <summary>
    /// Determines whether a time is within a range that is extended on both sides.
    /// </summary>
    /// <param name="targetMics">The time.</param>
    /// <param name="lowerBoundMics">The lower bound.</param>
    /// <param name="upperBoundMics">The upper bound.</param>
    /// <param name="margin">The extension of the range in microseconds.</param>
    /// <returns><see langword="true"/> if the time is within the extended range.</returns>
    public static bool IsWithinMargin(long targetMics, long lowerBoundMics, long upperBoundMics, long margin = Mics.DefaultMarginMics)
        => (lowerBoundMics - margin <= targetMics) && (targetMics <= upperBoundMics + margin);

    /// <summary>
    /// Creates an inclusive range from <see cref="Mics.FastCorrected"/> to that timestamp plus the specified duration.
    /// </summary>
    /// <param name="period">The duration in microseconds.</param>
    /// <returns><see cref="MicsRange"/>.</returns>
    public static MicsRange FromFastCorrectedToFuture(long period)
    {
        var current = Mics.FastCorrected;
        return new MicsRange(current, current + period);
    }

    /// <summary>
    /// Creates a range from <see cref="Mics.FastSystem"/> into the future.
    /// </summary>
    /// <param name="period">The duration in microseconds.</param>
    /// <returns>The range.</returns>
    public static MicsRange FromFastSystemToFuture(long period)
    {
        var lower = Mics.FastSystem;
        return new(lower, lower + period);
    }

    /// <summary>
    /// Creates a range from the past to <see cref="Mics.FastSystem"/>.
    /// </summary>
    /// <param name="period">The duration in microseconds.</param>
    /// <returns>The range.</returns>
    public static MicsRange FromPastToFastSystem(long period)
    {
        var upper = Mics.FastSystem;
        return new(upper - period, upper);
    }

    /// <summary>
    /// Creates a range from the past to <see cref="Mics.FastCorrected"/>, for example to check <see cref="ISignAndVerify.SignedMics"/>.
    /// </summary>
    /// <param name="period">The duration in microseconds.</param>
    /// <returns>The range.</returns>
    public static MicsRange FromPastToFastCorrected(long period)
    {
        var upper = Mics.FastCorrected;
        return new(upper - period, upper);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="MicsRange"/> struct.
    /// </summary>
    /// <param name="lowerBoundMics">The lower bound.</param>
    /// <param name="upperBoundMics">The upper bound.</param>
    public MicsRange(long lowerBoundMics, long upperBoundMics)
    {
        this.LowerBound = lowerBoundMics;
        this.UpperBound = upperBoundMics;
    }

    #region FieldAndProperty

    /// <summary>
    /// The lower bound, which is included.
    /// </summary>
    public readonly long LowerBound;

    /// <summary>
    /// The upper bound, which is included.
    /// </summary>
    public readonly long UpperBound;

    #endregion

    /// <summary>
    /// Creates a range from <see cref="Mics.FastSystem"/> into the future.
    /// </summary>
    /// <param name="days">The duration in days.</param>
    /// <returns>The range.</returns>
    public static MicsRange DaysFromFastSystem(double days)
        => FromFastSystemToFuture((long)(days * Mics.MicsPerDay));

    /// <summary>
    /// Creates a range from <see cref="Mics.FastSystem"/> into the future.
    /// </summary>
    /// <param name="hours">The duration in hours.</param>
    /// <returns>The range.</returns>
    public static MicsRange HoursFromFastSystem(double hours)
        => FromFastSystemToFuture((long)(hours * Mics.MicsPerHour));

    /// <summary>
    /// Creates a range from <see cref="Mics.FastSystem"/> into the future.
    /// </summary>
    /// <param name="minutes">The duration in minutes.</param>
    /// <returns>The range.</returns>
    public static MicsRange MinutesFromFastSystem(double minutes)
        => FromFastSystemToFuture((long)(minutes * Mics.MicsPerMinute));

    /// <summary>
    /// Creates a range from <see cref="Mics.FastSystem"/> into the future.
    /// </summary>
    /// <param name="seconds">The duration in seconds.</param>
    /// <returns>The range.</returns>
    public static MicsRange SecondsFromFastSystem(double seconds)
        => FromFastSystemToFuture((long)(seconds * Mics.MicsPerSecond));

    /// <summary>
    /// Creates a range from <see cref="Mics.FastSystem"/> into the future.
    /// </summary>
    /// <param name="milliseconds">The duration in milliseconds.</param>
    /// <returns>The range.</returns>
    public static MicsRange MillisecondsFromFastSystem(double milliseconds)
        => FromFastSystemToFuture((long)(milliseconds * Mics.MicsPerMillisecond));

    /// <summary>
    /// Creates a range from <see cref="Mics.FastSystem"/> into the future.
    /// </summary>
    /// <param name="microseconds">The duration in microseconds.</param>
    /// <returns>The range.</returns>
    public static MicsRange MicrosecondsFromFastSystem(double microseconds)
        => FromFastSystemToFuture((long)microseconds);

    /// <summary>
    /// Determines whether a time is within this range.
    /// </summary>
    /// <param name="targetMics">The time.</param>
    /// <returns><see langword="true"/> if the time is within the range.</returns>
    public bool IsWithin(long targetMics)
        => this.LowerBound <= targetMics && targetMics <= this.UpperBound;

    /// <summary>
    /// Determines whether a time is within this range extended on both sides.
    /// </summary>
    /// <param name="targetMics">The time.</param>
    /// <param name="margin">The extension of the range in microseconds.</param>
    /// <returns><see langword="true"/> if the time is within the extended range.</returns>
    public bool IsWithinMargin(long targetMics, long margin = Mics.DefaultMarginMics)
        => (this.LowerBound - margin) <= targetMics && targetMics <= (this.UpperBound + margin);
}
