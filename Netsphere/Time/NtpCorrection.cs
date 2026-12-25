// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Net.Sockets;
using System.Runtime.CompilerServices;

namespace Netsphere.Misc;

/// <summary>
/// Queries NTP servers and maintains the clock correction offset.
/// </summary>
[TinyhandObject(LockMemberName = "lockObject", ExplicitKeysOnly = true, UseServiceProvider = true)]
public sealed partial class NtpCorrection
{
    /// <summary>
    /// The recommended name of the file in which the application stores the correction with Tinyhand.
    /// </summary>
    public const string Filename = "NtpCorrection.tinyhand";

    private const int ParallelNumber = 2;
    private const int MaxRoundtripMilliseconds = 1000;
    private const int MaxAttempts = 3;
    private const long MaxSampleAgeMics = 2 * Mics.MicsPerHour; // Two correction intervals. Older measurements are not averaged.
    private const long MaxDivergenceChangeMilliseconds = 1_000; // Between two corrections, the fixed clock and the system clock drift apart by less.
    private static readonly TimeSpan ReceiveTimeout = TimeSpan.FromSeconds(1);
    private static Func<long>? fixedClockDivergenceForTest;
    private int port = 123;
    private string[] hostNames =
    {
        "pool.ntp.org",
        "time.aws.com",
        "time.google.com",
        "time.facebook.com",
        "time.windows.com",
        "ntp.nict.jp",
        "time-a-g.nist.gov",
    };

    [TinyhandObject]
    [ValueLinkObject]
    private partial class Item
    {
        [Link(Type = ChainType.List, Name = "List", Primary = true)]
        public Item()
        {
        }

        public Item(string hostname)
        {
            this.hostname = hostname;
        }

        [IgnoreMember]
        public long RetrievedMics { get; set; }

        [IgnoreMember]
        public long TimeoffsetMilliseconds { get; set; }

        [Link(Type = ChainType.Ordered, GenerateValue = true)]
        [Key(0)]
        private string hostname = string.Empty;

        [Link(Type = ChainType.Ordered, Accessibility = ValueLinkAccessibility.Public, GenerateValue = true)]
        [Key(1)]
        private int roundtripMilliseconds = MaxRoundtripMilliseconds;
    }

    #region FieldAndProperty

    private ILogger<NtpCorrection>? logger;

    private Lock lockObject = new();

    /// <summary>
    /// Gets or sets the time of the last correction by <see cref="Netsphere.Machines.NtpMachine"/>, in microseconds (UTC).
    /// </summary>
    [Key(0)]
    public long LastCorrectedMics { get; set; }

    [Key(1)]
    private Item.GoshujinClass goshujin = new();

    [Key(2)]
    private int timeoffsetCount;

    private long meanTimeoffset; // The time of the servers minus the fixed clock of this process, in milliseconds.

    private int answeredCount; // Incremented for every measured answer, so that a round of Correct() can tell whether it was answered. using (this.lockObject.EnterScope())

    [Key(3)]
    private long StoredTimeoffset
    {// The offset is measured against the fixed clock, which starts anew with each process. It is stored relative to the system clock, so that the next process can convert it to its own fixed clock.
        get => this.timeoffsetCount == 0 ? 0 : this.meanTimeoffset + GetFixedClockDivergence();
        set => this.meanTimeoffset = value - GetFixedClockDivergence();
    }

    private bool setNtpCorrection;

    private long lastDivergence; // GetFixedClockDivergence() when the servers were last asked. using (this.lockObject.EnterScope())

    #endregion

    /// <summary>
    /// Initializes a new instance of the <see cref="NtpCorrection"/> class. The service provider creates it.
    /// </summary>
    /// <param name="logger">The logger.</param>
    public NtpCorrection(ILogger<NtpCorrection> logger)
    {
        this.logger = logger;
    }

    /// <summary>
    /// Applies the stored correction. The deserializer calls this method.
    /// </summary>
    [TinyhandOnDeserialized]
    public void OnDeserialized()
    {
        this.AddHostnames();

        using (this.lockObject.EnterScope())
        {
            if (this.timeoffsetCount > 0)
            {// A persisted correction is reported as valid (NtpMachine skips correction for an hour), so install it for the corrected clocks.
                this.SetNtpCorrection();
            }
            else
            {// No measurement: the stored value is not an offset.
                this.meanTimeoffset = 0;
            }
        }
    }

    /// <summary>
    /// Asks two servers for the time and updates the correction of <see cref="Time.GetCorrected()"/> and <see cref="Mics.GetCorrected()"/>. Other servers are tried if no server answers. A server is asked at most once an hour, unless the computer was suspended or its clock was set.
    /// The correction is the mean of the measurements of the last two hours.
    /// </summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task that completes when the servers answered or all of them failed. Check the result with <see cref="GetTimeOffset()"/>.</returns>
    public Task Correct(CancellationToken cancellationToken)
        => this.TryCorrect(cancellationToken);

    /// <summary>
    /// Measures the difference between the clock of a server and the clock of this computer without applying it.
    /// </summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The difference to add to the clock of this computer. It is also zero if no server answered.</returns>
    public async Task<TimeSpan> SendAndReceiveOffset(CancellationToken cancellationToken = default)
    {
        var packet = await this.ExchangePacket(cancellationToken).ConfigureAwait(false);
        if (packet is null)
        {
            return default;
        }

        return packet.TimeOffset;
    }

    /// <summary>
    /// Measures the difference to a server once, and applies it to <see cref="Time.GetCorrected()"/>, <see cref="Mics.GetCorrected()"/>, and the timestamps of the logger.
    /// </summary>
    /// <param name="logger">Receives the result, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>A task that completes when a server answered or three servers failed. Nothing is changed after a failure.</returns>
    public async Task CorrectMicsAndUnitLogger(ILogger? logger = default, CancellationToken cancellationToken = default)
    {
        // SendAndReceiveOffset() returns zero on failure, which must not be applied as a measured offset.
        var packet = await this.ExchangePacket(cancellationToken).ConfigureAwait(false);
        if (packet is null)
        {
            logger?.GetWriter(LogLevel.Warning)?.Write("Correction failed");
            return;
        }

        var offset = packet.TimeOffset;
        LogUnit.SetTimestampOffset(ToSystemClockOffset(offset));
        using (this.lockObject.EnterScope())
        {
            if (this.timeoffsetCount <= 1)
            {
                this.meanTimeoffset = (long)offset.TotalMilliseconds;
                this.timeoffsetCount = 1;
                this.SetNtpCorrection();
            }
        }

        logger?.GetWriter(LogLevel.Information)?.Write($"Corrected: {offset.ToString()}");
    }

    /// <summary>
    /// Asks one server at random to check the network.
    /// </summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns><see langword="true"/> if the server answered within a second.</returns>
    public async Task<bool> CheckConnection(CancellationToken cancellationToken)
    {
        if (this.hostNames.Length == 0)
        {
            return false;
        }

        var hostname = this.hostNames[RandomVault.Xoshiro.NextInt32(this.hostNames.Length)];
        return await this.ExchangePacket(hostname, cancellationToken).ConfigureAwait(false) is not null;
    }

    /// <summary>
    /// Gets the current correction.
    /// </summary>
    /// <returns>The mean difference in milliseconds, and the number of servers it is based on. The number is zero if there is no correction.</returns>
    public (long MeanTimeoffset, int TimeoffsetCount) GetTimeOffset()
        => (this.meanTimeoffset, this.timeoffsetCount);

    /// <summary>
    /// Gets the corrected time (UTC).
    /// </summary>
    /// <param name="utcNow">The corrected time, or the time of this computer if there is no correction.</param>
    /// <returns><see langword="true"/> if the time is corrected.</returns>
    public bool TryGetCorrectedUtcNow(out DateTime utcNow)
    {
        if (this.timeoffsetCount == 0)
        {
            utcNow = Time.GetFixedUtcNow();
            return false;
        }
        else
        {
            utcNow = Time.GetFixedUtcNow() + TimeSpan.FromMilliseconds(this.meanTimeoffset);
            return true;
        }
    }

    /// <summary>
    /// Gets the corrected time in microseconds (UTC).
    /// </summary>
    /// <param name="mics">The corrected time, or the time of this computer if there is no correction.</param>
    /// <returns><see langword="true"/> if the time is corrected.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryGetCorrectedMics(out long mics)
    {
        if (this.timeoffsetCount == 0)
        {
            mics = Mics.GetFixedUtcNow();
            return false;
        }
        else
        {
            mics = Mics.GetFixedUtcNow() + Mics.FromMilliseconds(this.meanTimeoffset);
            return true;
        }
    }

    /// <summary>
    /// Restores the list of servers, from which servers that did not answer were removed.
    /// </summary>
    public void AddHostnames()
    {
        using (this.lockObject.EnterScope())
        {
            this.AddHostnamesInternal();
        }
    }

    /// <summary>
    /// Converts an offset of the fixed clock, as measured, to an offset of the system clock, as the logger uses it.
    /// </summary>
    /// <param name="offset">The time of the servers minus the fixed clock.</param>
    /// <returns>The time of the servers minus the system clock.</returns>
    internal static TimeSpan ToSystemClockOffset(TimeSpan offset)
        => offset + TimeSpan.FromMilliseconds(GetFixedClockDivergence());

    internal static void SetFixedClockDivergenceForTest(Func<long>? getMilliseconds)
        => fixedClockDivergenceForTest = getMilliseconds;

    /// <summary>
    /// Does the work of <see cref="Correct(CancellationToken)"/>, and reports whether the servers that were asked answered.
    /// </summary>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns><see langword="false"/> if servers were asked and none of them answered; the previous correction, if any, stays in use. <see langword="true"/> if a server answered, if no server was due, or if the operation was canceled.</returns>
    internal async Task<bool> TryCorrect(CancellationToken cancellationToken)
    {
        using (this.lockObject.EnterScope())
        {
            if (this.goshujin.Count == 0)
            {// Failed hosts are removed; restore the list (once per call, so that retries still end) so that a run of network failures does not stop correction permanently.
                this.AddHostnamesInternal();
            }

            var divergence = GetFixedClockDivergence();
            if (Math.Abs(divergence - this.lastDivergence) > MaxDivergenceChangeMilliseconds)
            {// The fixed clock has stopped for a while (Linux and macOS do not count the time in which the computer was suspended), or the system clock was set.
                // After a suspension, the earlier measurements are wrong by its duration, and the fixed clock says that they are recent. So the servers are asked again, and only the new answers count.
                foreach (var x in this.goshujin)
                {
                    x.RetrievedMics = 0;
                }
            }

            this.lastDivergence = divergence;
        }

        var asked = false;
Retry:
        string[] hostnames;
        int answered;
        using (this.lockObject.EnterScope())
        {
            var current = Mics.GetFixedUtcNow();
            var range = new MicsRange(current - Mics.FromHours(1), current);
            hostnames = this.goshujin.RoundtripMillisecondsChain.Where(x => !range.IsWithin(x.RetrievedMics)).Select(x => x.HostnameValue).Take(ParallelNumber).ToArray();
            answered = this.answeredCount;
        }

        if (hostnames.Length == 0)
        {// Every host answered within the last hour, or every host that was asked has failed and was removed.
            return !asked;
        }

        asked = true;
        try
        {
            await Parallel.ForEachAsync(hostnames, cancellationToken, this.Process).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return true;
        }

        bool unanswered;
        using (this.lockObject.EnterScope())
        {// The answers of this round decide, not the number of measurements: an older correction must not hide a round in which every host failed.
            unanswered = this.answeredCount == answered;
        }

        if (unanswered && !cancellationToken.IsCancellationRequested)
        {// The loop ends, because a host that failed is removed and a host that answered is not asked again within the hour.
            this.logger?.GetWriter(LogLevel.Error)?.Write("Retry");
            goto Retry;
        }

        return true;
    }

    internal void SetHostnamesForTest(string[] hostNames, int port)
    {
        this.hostNames = hostNames;
        this.port = port;
    }

    internal void AgeMeasurementsForTest(long mics)
    {// Moves every measurement into the past, as if the time had passed. The mean is not updated, as it is not updated by the passing of time.
        using (this.lockObject.EnterScope())
        {
            foreach (var x in this.goshujin)
            {
                if (x.RetrievedMics != 0)
                {
                    x.RetrievedMics -= mics;
                }
            }
        }
    }

    /// <summary>
    /// Determines whether the last correction is still in use, that is, measured less than an hour ago.
    /// </summary>
    /// <param name="utcNowMics">The current time in microseconds (UTC).</param>
    /// <param name="remainingMics">The time in microseconds until the next correction.</param>
    /// <returns><see langword="true"/> if the next correction can wait.</returns>
    internal bool TryGetTimeUntilNextCorrection(long utcNowMics, out long remainingMics)
    {// Without a measurement there is no correction to keep. An earlier version also stored the time of an attempt in which every server failed.
        var dif = utcNowMics - this.LastCorrectedMics;
        if (dif > 0 && dif < Mics.FromHours(1) && this.timeoffsetCount > 0)
        {
            remainingMics = Mics.FromHours(1) - dif;
            return true;
        }

        remainingMics = 0;
        return false;
    }

    private static long GetFixedClockDivergence()
    {// The fixed clock minus the system clock, in milliseconds. They differ after the system clock was set, or after a long uptime.
        return fixedClockDivergenceForTest is { } getMilliseconds
            ? getMilliseconds()
            : (long)(Time.GetFixedUtcNow() - Time.GetUtcNow()).TotalMilliseconds;
    }

    private async Task<NtpPacket?> ExchangePacket(CancellationToken cancellationToken)
    {
        string[] hostnames;
        using (this.lockObject.EnterScope())
        {
            if (this.goshujin.Count == 0)
            {// The instance is new (hosts are added on deserialization), or all hosts have failed.
                this.AddHostnamesInternal();
            }

            hostnames = this.goshujin.RoundtripMillisecondsChain.Select(x => x.HostnameValue).Take(MaxAttempts).ToArray();
        }

        foreach (var x in hostnames)
        {// The fastest host first.
            var packet = await this.ExchangePacket(x, cancellationToken).ConfigureAwait(false);
            if (packet is not null || cancellationToken.IsCancellationRequested)
            {
                return packet;
            }
        }

        return default;
    }

    private async Task<NtpPacket?> ExchangePacket(string hostname, CancellationToken cancellationToken)
    {// Cancels the name resolution and the receive on timeout; WaitAsync would leave them pending until the socket is disposed.
        using var client = new UdpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ReceiveTimeout);
        try
        {
            await client.Client.ConnectAsync(hostname, this.port, timeout.Token).ConfigureAwait(false);
            var request = NtpPacket.CreateSendPacket();
            await client.SendAsync(request.PacketData, timeout.Token).ConfigureAwait(false);
            var result = await client.ReceiveAsync(timeout.Token).ConfigureAwait(false);
            var response = new NtpPacket(result.Buffer);
            return response.IsResponseTo(request) ? response : default;
        }
        catch
        {
            return default;
        }
    }

    private void AddHostnamesInternal()
    {// using (this.lockObject.EnterScope())
        foreach (var x in this.hostNames)
        {
            if (!this.goshujin.HostnameChain.ContainsKey(x))
            {
                this.goshujin.Add(new Item(x));
            }
        }

        // Reset host
        foreach (var x in this.goshujin)
        {
            x.RetrievedMics = 0;
        }
    }

    private async ValueTask Process(string hostname, CancellationToken cancellationToken)
    {
        var packet = await this.ExchangePacket(hostname, cancellationToken).ConfigureAwait(false);
        if (packet is null)
        {
            if (cancellationToken.IsCancellationRequested)
            {// Shutting down: the host did not fail.
                return;
            }

            this.logger?.GetWriter(LogLevel.Error)?.Write($"{hostname}");
            using (this.lockObject.EnterScope())
            {
                var item = this.goshujin.HostnameChain.FindFirst(hostname);
                if (item != null)
                {// Remove item
                    item.Goshujin = null;
                }
            }

            return;
        }

        this.logger?.GetWriter(LogLevel.Debug)?.Write($"{hostname}, RoundtripTime: {(int)packet.RoundtripTime.TotalMilliseconds} ms, TimeOffset: {(int)packet.TimeOffset.TotalMilliseconds} ms");

        using (this.lockObject.EnterScope())
        {
            var item = this.goshujin.HostnameChain.FindFirst(hostname);
            if (item != null)
            {
                item.RetrievedMics = Mics.GetFixedUtcNow();
                item.TimeoffsetMilliseconds = (long)packet.TimeOffset.TotalMilliseconds;
                item.RoundtripMillisecondsValue = (int)packet.RoundtripTime.TotalMilliseconds;
                this.answeredCount++;
                this.UpdateTimeoffset();

                this.logger?.GetWriter(LogLevel.Information)?.Write($"{hostname} {item.RoundtripMillisecondsValue}ms");
            }
        }
    }

    private void SetNtpCorrection()
    {// using (this.lockObject.EnterScope())
        if (!this.setNtpCorrection)
        {
            this.setNtpCorrection = true;
            Time.SetNtpCorrection(this);
        }
    }

    private void UpdateTimeoffset()
    {// using (this.lockObject.EnterScope())
        int count = 0;
        long timeoffset = 0;

        // An offset is measured against the fixed clock, which is not disciplined, so a sample is wrong by the drift of that clock since it was taken.
        // Only the two fastest hosts are asked again each hour; the sample of another host would stay in the mean for the lifetime of the process.
        var limit = Mics.GetFixedUtcNow() - MaxSampleAgeMics;
        foreach (var x in this.goshujin)
        {
            if (x.RetrievedMics != 0 && x.RetrievedMics >= limit)
            {
                count++;
                timeoffset += x.TimeoffsetMilliseconds;
            }
        }

        this.timeoffsetCount = count;
        if (count != 0)
        {
            this.meanTimeoffset = timeoffset / count;
            this.SetNtpCorrection();
        }
        else
        {
            this.meanTimeoffset = 0;
        }
    }
}
