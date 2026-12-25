// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere.Misc;

namespace Netsphere.Machines;

/// <summary>
/// Schedules NTP clock correction in the background.
/// </summary>
[MachineObject(UseServiceProvider = true)]
public partial class NtpMachine : Machine
{
    /// <summary>
    /// Initializes a new instance of the <see cref="NtpMachine"/> class. The service provider creates it.
    /// </summary>
    /// <param name="logger">The logger.</param>
    /// <param name="netBase">The options and keys of this node.</param>
    /// <param name="netUnit">The network unit.</param>
    /// <param name="ntpCorrection">The correction to update.</param>
    public NtpMachine(ILogger<NtpMachine> logger, NetBase netBase, NetUnit netUnit, NtpCorrection ntpCorrection)
    {
        this.logger = logger;
        this.NetBase = netBase;
        this.NetUnit = netUnit;
        this.ntpCorrection = ntpCorrection;

        this.DefaultInterval = TimeSpan.FromSeconds(5);
    }

    /// <summary>
    /// Gets the options and keys of this node.
    /// </summary>
    public NetBase NetBase { get; }

    /// <summary>
    /// Gets the network unit.
    /// </summary>
    public NetUnit NetUnit { get; }

    /// <summary>
    /// Corrects the clock once an hour.
    /// </summary>
    /// <param name="parameter">The state parameter.</param>
    /// <returns>The state result.</returns>
    [StateMethod(0)]
    protected async Task<StateResult> Initial(StateParameter parameter)
    {
        bool corrected;
        DateTime correctedNow;

        if (this.ntpCorrection.TryGetTimeUntilNextCorrection(Mics.GetUtcNow(), out var remaining))
        {// Already correctedd
            corrected = this.ntpCorrection.TryGetCorrectedUtcNow(out correctedNow);
            this.logger.GetWriter()?.Write($"Already corrected {corrected}, {correctedNow.ToString()}");
            this.SetLoggerTimeOffset();

            var ts = remaining.MicsToTimeSpan();
            this.TimeUntilRun = ts;
            return StateResult.Continue;
        }

        var startedMics = Mics.GetUtcNow();
        var answered = await this.ntpCorrection.TryCorrect(this.CancellationToken).ConfigureAwait(false);

        var timeoffset = this.ntpCorrection.GetTimeOffset();
        if (!answered || timeoffset.TimeoffsetCount == 0)
        {// No server answered. This also holds while an older correction is in use: it stays in use, but it must not be reported as a new correction that is good for another hour.
            if (!this.CancellationToken.IsCancellationRequested)
            {// Once per entry: the state method runs repeatedly. Not on termination: a round that was canceled is not a failure of the servers.
                this.logger.GetWriter(LogLevel.Warning)?.Write($"Safe-hold mode");
            }

            this.safeHoldInterval = this.DefaultInterval;
            this.TimeUntilRun = this.DefaultInterval; // A manual run does not reset it, and the rest of an hour may be left.
            this.ChangeState(State.SafeHoldMode, false);
            return StateResult.Continue;
        }

        if (this.CancellationToken.IsCancellationRequested)
        {// The termination has canceled the round. The older correction stays in use, but it is not a new one: see below.
            return StateResult.Continue;
        }

        this.ntpCorrection.LastCorrectedMics = startedMics; // Not by a round without an answer: an application that stores the correction and starts again would keep an older one for the rest of an hour.
        this.logger.GetWriter(LogLevel.Debug)?.Write($"Timeoffset {timeoffset.MeanTimeoffset} ms [{timeoffset.TimeoffsetCount}]");
        this.SetLoggerTimeOffset();

        corrected = this.ntpCorrection.TryGetCorrectedUtcNow(out correctedNow);
        this.logger.GetWriter()?.Write($"Corrected {corrected}, {correctedNow.ToString()}");

        this.TimeUntilRun = TimeSpan.FromHours(1);
        return StateResult.Continue;
    }

    /// <summary>
    /// Waits until a server answers after all servers have failed. The interval between the checks is doubled up to five minutes.
    /// </summary>
    /// <param name="parameter">The state parameter.</param>
    /// <returns>The state result.</returns>
    [StateMethod]
    protected async Task<StateResult> SafeHoldMode(StateParameter parameter)
    {
        if (await this.ntpCorrection.CheckConnection(this.CancellationToken).ConfigureAwait(false))
        {
            this.logger.GetWriter(LogLevel.Information)?.Write($"Safe-hold mode ended");
            this.ntpCorrection.AddHostnames();
            this.ntpCorrection.LastCorrectedMics = 0; // The mode can also be entered from outside while a correction is in use; otherwise Initial would skip correction for up to an hour.
            this.safeHoldInterval = default;
            this.TimeUntilRun = this.DefaultInterval; // A manual run does not reset it, and the rest of the backoff interval may be left.
            this.ChangeState(State.Initial);
            return StateResult.Continue;
        }

        // An offline node would otherwise send a request (and write a log line) every five seconds without end.
        // The comparison with the default interval covers a machine that entered this state in another way: an interval of zero would run it with each pass of the timer.
        var next = this.safeHoldInterval < this.DefaultInterval ? this.DefaultInterval : this.safeHoldInterval * 2;
        this.safeHoldInterval = next > MaxSafeHoldInterval ? MaxSafeHoldInterval : next;
        this.TimeUntilRun = this.safeHoldInterval;
        return StateResult.Continue;
    }

    private void SetLoggerTimeOffset()
    {
        var offset = this.ntpCorrection.GetTimeOffset();
        LogUnit.SetTimestampOffset(NtpCorrection.ToSystemClockOffset(TimeSpan.FromMilliseconds(offset.MeanTimeoffset)));
    }

    private static readonly TimeSpan MaxSafeHoldInterval = TimeSpan.FromMinutes(5);

    private ILogger<NtpMachine> logger;
    private NtpCorrection ntpCorrection;
    private TimeSpan safeHoldInterval; // The time until the next check in safe-hold mode.
}
