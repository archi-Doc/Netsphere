// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

#pragma warning disable SA1401 // Fields should be private

namespace Netsphere.Misc;

/// <summary>
/// Estimates a corrected UTC clock from sampled time differences.
/// </summary>
public partial class TimeCorrection
{
    /// <summary>
    /// The maximum number of time corrections.
    /// </summary>
    public const uint MaxCorrections = 1_000;

    /// <summary>
    /// The minimum number of corrections required for a valid corrected mics/time.
    /// </summary>
    public const uint MinCorrections = 10;

    /// <summary>
    /// Indicates whether enough samples were available to correct the clock.
    /// </summary>
    public enum Result
    {
        /// <summary>
        /// There are not enough samples. The time of this computer is returned.
        /// </summary>
        NotCorrected,

        /// <summary>
        /// The time is corrected.
        /// </summary>
        Corrected,
    }

    [ValueLinkObject]
    private partial class TimeDifference
    {
        [Link(Type = ChainType.QueueList, Name = "Queue")]
        internal TimeDifference(long difference)
        {
            this.Difference = difference;
        }

        [Link(Type = ChainType.Ordered)]
        internal long Difference;
    }

    static TimeCorrection()
    {
        InitialUtcMics = Mics.GetUtcNow();
        InitialSystemMics = Mics.GetSystem();

        initialDifference = InitialUtcMics - InitialSystemMics;
        timeCorrections = new();
    }

    /// <summary>
    /// Gets the corrected time in microseconds expressed as UTC.
    /// </summary>
    /// <param name="correctedMics">The corrected <see cref="Mics"/>.</param>
    /// <returns><see cref="Result"/>.</returns>
    public static Result GetCorrectedMics(out long correctedMics)
    {
        var currentMics = Mics.GetSystem() - InitialSystemMics + InitialUtcMics;
        if (timeCorrections.QueueChain.Count < MinCorrections)
        {
            correctedMics = currentMics;
            return Result.NotCorrected;
        }

        var difference = GetCollectionDifference(currentMics);
        correctedMics = currentMics + difference;

        return Result.Corrected;
    }

    /// <summary>
    /// Adds a sample, for example the time reported by another node. The mean of the middle half of the samples is used, so that wrong samples have little effect.
    /// </summary>
    /// <param name="utcMics">The current time in microseconds (UTC) according to the source.</param>
    public static void AddCorrection(long utcMics)
    {
        var difference = utcMics - (Mics.GetSystem() + initialDifference);

        lock (timeCorrections)
        {
            var c = new TimeDifference(difference);
            c.Goshujin = timeCorrections;

            while (timeCorrections.QueueChain.Count > MaxCorrections)
            {
                if (timeCorrections.QueueChain.TryPeek(out var result))
                {
                    result.Goshujin = null;
                }
            }
        }
    }

    private static long GetCollectionDifference(long currentMics)
    {
        var diff = correctionDifference;
        if (diff != 0 && System.Math.Abs(currentMics - correctionMics) < Mics.FromSeconds(1.0d))
        {
            return diff;
        }

        lock (timeCorrections)
        {// Calculate the average of the differences in the middle half.
            var half = timeCorrections.DifferenceChain.Count >> 1;
            var quarter = timeCorrections.DifferenceChain.Count >> 2;

            var node = timeCorrections.DifferenceChain.First;
            for (var i = 0; i < quarter; i++)
            {
                node = node!.DifferenceLink.Next;
            }

            long total = 0;
            for (var i = 0; i < half; i++)
            {
                total += node!.Difference;
                node = node!.DifferenceLink.Next;
            }

            diff = total / half;
            correctionDifference = diff;
            correctionMics = currentMics;
        }

        return diff;
    }

    /// <summary>
    /// Gets the time at which the process started, in microseconds (UTC).
    /// </summary>
    public static long InitialUtcMics { get; }

    /// <summary>
    /// Gets the value of <see cref="Mics.GetSystem()"/> at which the process started.
    /// </summary>
    public static long InitialSystemMics { get; }

    private static long initialDifference;
    private static TimeDifference.GoshujinClass timeCorrections;
    private static long correctionDifference;
    private static long correctionMics;
}
