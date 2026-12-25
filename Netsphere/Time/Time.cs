// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using Netsphere.Misc;

#pragma warning disable CA2255

namespace Netsphere;

/// <summary>
/// Provides DateTime views of system, application, UTC, and corrected clocks.
/// </summary>
public static class Time
{
    /// <summary>
    /// The factor that converts a <see cref="Stopwatch"/> timestamp to ticks.
    /// </summary>
    public static readonly double TimestampToTicks;

    /// <summary>
    /// The factor that converts microseconds to ticks.
    /// </summary>
    public static readonly double MicsToTicks;
    private static readonly long FixedTimestamp; // Fixed timestamp at application startup.
    private static readonly DateTime FixedUtcNow; // Fixed DateTime at application startup.

    /// <summary>
    /// Initializes the clocks. It runs automatically when the library is loaded.
    /// </summary>
    [ModuleInitializer]
    public static void Initialize()
    {
        RuntimeHelpers.RunClassConstructor(typeof(Time).TypeHandle);
        RuntimeHelpers.RunClassConstructor(typeof(Mics).TypeHandle);
        RuntimeHelpers.RunClassConstructor(typeof(TimeCorrection).TypeHandle);
    }

    static Time()
    {
        TimestampToTicks = 10_000_000d / Stopwatch.Frequency;
        MicsToTicks = TimeSpan.TicksPerMicrosecond; // Exactly 10; the ratio of the two timestamp factors can round to 10.000000000000002.
        FixedTimestamp = Stopwatch.GetTimestamp();
        FixedUtcNow = DateTime.UtcNow;
    }

    /// <summary>
    /// Gets a DateTime from the monotonic stopwatch clock.
    /// </summary>
    /// <returns><see cref="DateTime"/>.</returns>
    public static DateTime GetSystem() => new DateTime((long)(Stopwatch.GetTimestamp() * TimestampToTicks));

    /// <summary>
    /// Gets elapsed application time as a <see cref="DateTime"/> relative to DateTime.MinValue.<br/>
    /// Not affected by manual date/time changes.
    /// </summary>
    /// <returns><see cref="DateTime"/>.</returns>
    public static DateTime GetApplication() => new DateTime(Mics.GetApplication() * TimeSpan.TicksPerMicrosecond);

    /// <summary>
    /// Gets a <see cref="DateTime"/> expressed as UTC.
    /// </summary>
    /// <returns><see cref="DateTime"/>.</returns>
    public static DateTime GetUtcNow() => DateTime.UtcNow;

    /// <summary>
    /// Gets a fixed <see cref="DateTime"/> expressed as UTC.
    /// Not affected by manual date/time changes.
    /// </summary>
    /// <returns><see cref="DateTime"/>.</returns>
    public static DateTime GetFixedUtcNow()
        => FixedUtcNow + TimeSpan.FromTicks((long)((Stopwatch.GetTimestamp() - FixedTimestamp) * TimestampToTicks));

    /// <summary>
    /// Gets a corrected <see cref="DateTime"/> expressed as UTC.
    /// </summary>
    /// <returns>The corrected <see cref="DateTime"/>.</returns>
    public static DateTime GetCorrected()
    {
        if (NtpCorrection is { } ntpCorrection)
        {// Ntp correction
            ntpCorrection.TryGetCorrectedUtcNow(out var utcNow);
            return utcNow;
        }

        TimeCorrection.GetCorrectedMics(out var mics);
        return new DateTime(mics * TimeSpan.TicksPerMicrosecond, DateTimeKind.Utc); // The same kind as with a correction: an unspecified kind is converted as local time.
    }

    /// <summary>
    /// Sets the correction used by <see cref="GetCorrected()"/> and <see cref="Mics.GetCorrected()"/>. <see cref="Netsphere.Misc.NtpCorrection"/> calls this method after its first measurement.
    /// </summary>
    /// <param name="ntpCorrection">The correction.</param>
    public static void SetNtpCorrection(NtpCorrection ntpCorrection)
        => NtpCorrection = ntpCorrection;

    /// <summary>
    /// Gets the correction used by <see cref="GetCorrected()"/>, or <see langword="null"/>.
    /// </summary>
    public static NtpCorrection? NtpCorrection { get; private set; }
}
