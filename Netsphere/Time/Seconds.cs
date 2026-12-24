// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere;

/// <summary>
/// Provides conversions and a system clock measured in whole seconds.
/// </summary>
public static class Seconds
{
    /// <summary>
    /// Represents an infinite duration.
    /// </summary>
    public const int Infinite = -1;

    /// <summary>
    /// The number of seconds in 365 days.
    /// </summary>
    public const int SecondsPerYear = 3600 * 24 * 365;

    /// <summary>
    /// The number of seconds in a day.
    /// </summary>
    public const int SecondsPerDay = 3600 * 24;

    /// <summary>
    /// The number of seconds in an hour.
    /// </summary>
    public const int SecondsPerHour = 3600;

    /// <summary>
    /// The number of seconds in a minute.
    /// </summary>
    public const int SecondsPerMinute = 60;

    /// <summary>
    /// Converts years of 365 days to seconds.
    /// </summary>
    /// <param name="years">The number of years.</param>
    /// <returns>The number of seconds.</returns>
    public static int FromYears(double years) => (int)(years * SecondsPerYear);

    /// <summary>
    /// Converts days to seconds.
    /// </summary>
    /// <param name="days">The number of days.</param>
    /// <returns>The number of seconds.</returns>
    public static int FromDays(double days) => (int)(days * SecondsPerDay);

    /// <summary>
    /// Converts hours to seconds.
    /// </summary>
    /// <param name="hours">The number of hours.</param>
    /// <returns>The number of seconds.</returns>
    public static int FromHours(double hours) => (int)(hours * SecondsPerHour);

    /// <summary>
    /// Converts minutes to seconds.
    /// </summary>
    /// <param name="minutes">The number of minutes.</param>
    /// <returns>The number of seconds.</returns>
    public static int FromMinutes(double minutes) => (int)(minutes * SecondsPerMinute);
}
