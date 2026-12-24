// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere.Misc;

namespace Netsphere.Machines;

/// <summary>
/// Schedules NTP clock correction in the background.
/// </summary>
[MachineObject(UseServiceProvider = true)]
public partial class NtpMachine : Machine
{
    private const string TimestampFormat = "MM-dd HH:mm:ss.fff K";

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

        var dif = Mics.GetUtcNow() - this.ntpCorrection.LastCorrectedMics;
        if (dif > 0 && dif < Mics.FromHours(1))
        {// Already correctedd
            corrected = this.ntpCorrection.TryGetCorrectedUtcNow(out correctedNow);
            this.logger.GetWriter()?.Write($"Already corrected {corrected}, {correctedNow.ToString()}");
            this.SetLoggerTimeOffset();

            var ts = (Mics.FromHours(1) - dif).MicsToTimeSpan();
            this.TimeUntilRun = ts;
            return StateResult.Continue;
        }

        this.ntpCorrection.LastCorrectedMics = Mics.GetUtcNow();
        await this.ntpCorrection.Correct(this.CancellationToken).ConfigureAwait(false);

        var timeoffset = this.ntpCorrection.GetTimeOffset();
        if (timeoffset.TimeoffsetCount == 0)
        {
            this.ChangeState(State.SafeHoldMode, false);
            return StateResult.Continue;
        }

        this.logger.GetWriter(LogLevel.Debug)?.Write($"Timeoffset {timeoffset.MeanTimeoffset} ms [{timeoffset.TimeoffsetCount}]");
        this.SetLoggerTimeOffset();

        corrected = this.ntpCorrection.TryGetCorrectedUtcNow(out correctedNow);
        this.logger.GetWriter()?.Write($"Corrected {corrected}, {correctedNow.ToString()}");

        this.TimeUntilRun = TimeSpan.FromHours(1);
        return StateResult.Continue;
    }

    /// <summary>
    /// Waits until a server answers after all servers have failed.
    /// </summary>
    /// <param name="parameter">The state parameter.</param>
    /// <returns>The state result.</returns>
    [StateMethod]
    protected async Task<StateResult> SafeHoldMode(StateParameter parameter)
    {
        this.logger?.GetWriter(LogLevel.Warning)?.Write($"Safe-hold mode");
        if (await this.ntpCorrection.CheckConnection(this.CancellationToken).ConfigureAwait(false))
        {
            this.ntpCorrection.AddHostnames();
            this.ntpCorrection.LastCorrectedMics = 0; // The failed attempt set it; otherwise Initial would skip correction for about an hour.
            this.ChangeState(State.Initial);
            return StateResult.Continue;
        }

        return StateResult.Continue;
    }

    private void SetLoggerTimeOffset()
    {
        var offset = this.ntpCorrection.GetTimeOffset();
        LogUnit.SetTimestampOffset(TimeSpan.FromMilliseconds(offset.MeanTimeoffset));
    }

    private ILogger<NtpMachine> logger;
    private NtpCorrection ntpCorrection;
}
