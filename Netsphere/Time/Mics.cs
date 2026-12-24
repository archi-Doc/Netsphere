// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using Netsphere.Misc;

namespace Netsphere;

/// <summary>
/// Provides microsecond clocks, cached timestamps, and time conversions.
/// </summary>
/// <remarks>The network sender refreshes cached timestamps while running. Use Get methods for fresh readings, or Update methods to refresh the caches explicitly.</remarks>
public static class Mics
{
    /// <summary>
    /// The default tolerance of <see cref="MicsRange.IsWithinMargin(long, long)"/> (5 seconds).
    /// </summary>
    public const long DefaultMarginMics = MicsPerSecond * 5; // 5 seconds

    /// <summary>
    /// The default update interval (100 milliseconds).
    /// </summary>
    public const long DefaultUpdateIntervalMics = MicsPerMillisecond * 100; // 100 milliseconds

    /// <summary>
    /// The number of microseconds in 365 days.
    /// </summary>
    public const long MicsPerYear = 31_536_000_000_000;

    /// <summary>
    /// The number of microseconds in a day.
    /// </summary>
    public const long MicsPerDay = 86_400_000_000;

    /// <summary>
    /// The number of microseconds in an hour.
    /// </summary>
    public const long MicsPerHour = 3_600_000_000;

    /// <summary>
    /// The number of microseconds in a minute.
    /// </summary>
    public const long MicsPerMinute = 60_000_000;

    /// <summary>
    /// The number of microseconds in a second.
    /// </summary>
    public const long MicsPerSecond = 1_000_000;

    /// <summary>
    /// The number of microseconds in a millisecond.
    /// </summary>
    public const long MicsPerMillisecond = 1_000;

    /// <summary>
    /// The number of microseconds in a nanosecond.
    /// </summary>
    public const double MicsPerNanosecond = 0.001d;

    /// <summary>
    /// The factor that converts a <see cref="Stopwatch"/> timestamp to microseconds.
    /// </summary>
    public static readonly double TimestampToMics;
    private static readonly long FixedMics; // Fixed mics at application startup.
    private static long fastSystemMics;
    private static long fastApplicationMics;
    private static long fastUtcNowMics;
    private static long fastFixedUtcNowMics;
    private static long fastCorrectedMics;
    private static long micsId;

    static Mics()
    {
        TimestampToMics = 1_000_000d / Stopwatch.Frequency;
        FixedMics = GetUtcNow() - (long)(Stopwatch.GetTimestamp() * TimestampToMics);
        UpdateFastSystem();
        UpdateFastApplication();
        UpdateFastUtcNow();
        UpdateFastFixedUtcNow();
        UpdateFastCorrected();
    }

    /// <summary>
    /// Gets the cached <see cref="Mics"/> (microseconds) from the monotonic stopwatch clock.
    /// </summary>
    public static long FastSystem => fastSystemMics;

    /// <summary>
    /// Gets the cached <see cref="Mics"/> (microseconds) since clock initialization.<br/>
    /// Not affected by manual date/time changes.
    /// </summary>
    public static long FastApplication => fastApplicationMics;

    /// <summary>
    /// Gets the cached <see cref="Mics"/> (microseconds) expressed as UTC.<br/>
    /// Microseconds since 0001-01-01 00:00:00 UTC.
    /// </summary>
    public static long FastUtcNow => fastUtcNowMics;

    /// <summary>
    /// Gets the cached fixed <see cref="Mics"/> (microseconds) expressed as UTC.<br/>
    /// Microseconds since 0001-01-01 00:00:00 UTC.<br/>
    /// Not affected by manual date/time changes.
    /// </summary>
    public static long FastFixedUtcNow => fastFixedUtcNowMics;

    /// <summary>
    /// Gets the cached corrected <see cref="Mics"/> expressed as UTC.<br/>
    /// Microseconds since 0001-01-01 00:00:00 UTC.
    /// </summary>
    public static long FastCorrected => fastCorrectedMics;

    /// <summary>
    /// Refreshes <see cref="FastSystem"/>.
    /// </summary>
    /// <returns>The new value.</returns>
    public static long UpdateFastSystem() => fastSystemMics = GetSystem();

    /// <summary>
    /// Refreshes <see cref="FastApplication"/>.
    /// </summary>
    /// <returns>The new value.</returns>
    public static long UpdateFastApplication() => fastApplicationMics = GetApplication();

    /// <summary>
    /// Refreshes <see cref="FastUtcNow"/>.
    /// </summary>
    /// <returns>The new value.</returns>
    public static long UpdateFastUtcNow() => fastUtcNowMics = GetUtcNow();

    /// <summary>
    /// Refreshes <see cref="FastFixedUtcNow"/>.
    /// </summary>
    /// <returns>The new value.</returns>
    public static long UpdateFastFixedUtcNow() => fastFixedUtcNowMics = GetFixedUtcNow();

    /// <summary>
    /// Refreshes <see cref="FastCorrected"/>.
    /// </summary>
    /// <returns>The new value.</returns>
    public static long UpdateFastCorrected()
    {
        fastCorrectedMics = GetCorrected();

        long current;
        do
        {
            current = micsId;
            if (current > fastCorrectedMics)
            {
                break;
            }
        }
        while (Interlocked.CompareExchange(ref micsId, fastCorrectedMics, current) != current);

        return fastCorrectedMics;
    }

    /// <summary>
    /// Creates an id that is unique within the process. Ids always increase, and they are based on the corrected time in microseconds.
    /// </summary>
    /// <returns>The id.</returns>
    public static long GetMicsId()
    {
        return Interlocked.Increment(ref micsId);
    }

    /// <summary>
    /// Gets the <see cref="Mics"/> (microseconds) from the monotonic stopwatch clock.
    /// </summary>
    /// <returns><see cref="Mics"/> (microseconds).</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long GetSystem() => (long)(Stopwatch.GetTimestamp() * TimestampToMics);

    /// <summary>
    /// Gets the <see cref="Mics"/> (microseconds) since clock initialization.<br/>
    /// Not affected by manual date/time changes.
    /// </summary>
    /// <returns><see cref="Mics"/> (microseconds).</returns>
    public static long GetApplication() => (long)(Stopwatch.GetTimestamp() * TimestampToMics) - TimeCorrection.InitialSystemMics;

    /// <summary>
    /// Gets the <see cref="Mics"/> (microseconds) expressed as UTC.<br/>
    /// Microseconds since 0001-01-01 00:00:00 UTC.
    /// </summary>
    /// <returns><see cref="Mics"/> (microseconds).</returns>
    public static long GetUtcNow() => DateTime.UtcNow.Ticks / TimeSpan.TicksPerMicrosecond; // Integer division: current tick counts exceed double precision.

    /// <summary>
    /// Gets the fixed <see cref="Mics"/> (microseconds) expressed as UTC.
    /// Not affected by manual date/time changes.
    /// </summary>
    /// <returns><see cref="Mics"/> (microseconds).</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long GetFixedUtcNow() => FixedMics + GetSystem();

    /// <summary>
    /// Gets the corrected time in microseconds expressed as UTC.
    /// </summary>
    /// <returns>The corrected <see cref="Mics"/>.</returns>
    public static long GetCorrected()
    {
        long mics;
        if (Time.NtpCorrection is { } ntpCorrection)
        {// Ntp correction
            ntpCorrection.TryGetCorrectedMics(out mics);
            return mics;
        }

        TimeCorrection.GetCorrectedMics(out mics);
        return mics;
    }

    /// <summary>
    /// Converts a number of days to <see cref="Mics"/> (microseconds).
    /// </summary>
    /// <param name="days">The number of days to convert.</param>
    /// <returns>The equivalent duration in microseconds.</returns>
    public static long FromDays(double days) => (long)(days * MicsPerDay);

    /// <summary>
    /// Converts a number of hours to <see cref="Mics"/> (microseconds).
    /// </summary>
    /// <param name="hours">The number of hours to convert.</param>
    /// <returns>The equivalent duration in microseconds.</returns>
    public static long FromHours(double hours) => (long)(hours * MicsPerHour);

    /// <summary>
    /// Converts a number of minutes to <see cref="Mics"/> (microseconds).
    /// </summary>
    /// <param name="minutes">The number of minutes to convert.</param>
    /// <returns>The equivalent duration in microseconds.</returns>
    public static long FromMinutes(double minutes) => (long)(minutes * MicsPerMinute);

    /// <summary>
    /// Converts a number of seconds to <see cref="Mics"/> (microseconds).
    /// </summary>
    /// <param name="seconds">The number of seconds to convert.</param>
    /// <returns>The equivalent duration in microseconds.</returns>
    public static long FromSeconds(double seconds) => (long)(seconds * MicsPerSecond);

    /// <summary>
    /// Converts a number of milliseconds to <see cref="Mics"/> (microseconds).
    /// </summary>
    /// <param name="milliseconds">The number of milliseconds to convert.</param>
    /// <returns>The equivalent duration in microseconds.</returns>
    public static long FromMilliseconds(double milliseconds) => (long)(milliseconds * MicsPerMillisecond);

    /// <summary>
    /// Converts a number of microseconds to <see cref="Mics"/>.
    /// </summary>
    /// <param name="microseconds">The number of microseconds to convert.</param>
    /// <returns>The input value represented as microseconds.</returns>
    public static long FromMicroseconds(double microseconds) => (long)microseconds;

    /// <summary>
    /// Converts a number of nanoseconds to <see cref="Mics"/> (microseconds).
    /// </summary>
    /// <param name="nanoseconds">The number of nanoseconds to convert.</param>
    /// <returns>The equivalent duration in microseconds.</returns>
    public static long FromNanoseconds(double nanoseconds) => (long)(nanoseconds * MicsPerNanosecond);

    /// <summary>
    /// Converts a <see cref="TimeSpan"/> value to <see cref="Mics"/> (microseconds).
    /// </summary>
    /// <param name="timespan">The <see cref="TimeSpan"/> to convert.</param>
    /// <returns>The equivalent duration in microseconds.</returns>
    public static long FromTimeSpan(TimeSpan timespan) => timespan.Ticks / TimeSpan.TicksPerMicrosecond;
}
