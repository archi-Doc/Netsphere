// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Arc.Threading;
using Arc.Unit;
using BigMachines;
using BigMachines.Control;
using Microsoft.Extensions.DependencyInjection;
using Netsphere;
using Netsphere.Logging;
using Netsphere.Machines;
using Netsphere.Misc;
using Netsphere.Relay;
using Netsphere.Stats;
using Tinyhand;
using Xunit;

namespace xUnitTest.NetsphereTest;

[Collection(NetFixtureCollection.Name)] // The corrected clock, the offset of the log timestamps and the serializer's service provider are process-wide.
public class TimeLoggingFixTest : IDisposable
{
    private const ushort Port = 50001;
    private const int MaxAttempts = 5;
    private static readonly TimeSpan LateAnswer = TimeSpan.FromMilliseconds(900); // An exchange that ends by its timeout takes a second.
    private static readonly string FailingHost = new('x', 300); // Too long for a host name, so it fails without a DNS query.
    private static readonly string[] LocalHosts = ["127.0.0.1", "127.1", "127.0.1", "2130706433"]; // Four spellings of the loopback address, which the correction takes for four hosts. They are parsed, so that no name is resolved.
    private static readonly IPAddress Ipv4 = IPAddress.Parse("8.8.4.4");

    private readonly NetFixture fixture;
    private readonly LogUnit logUnit;

    public TimeLoggingFixTest(NetFixture fixture)
    {
        this.fixture = fixture;
        this.logUnit = fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>();
    }

    public void Dispose()
    {
        Time.SetNtpCorrection(default!);
        NtpCorrection.SetFixedClockDivergenceForTest(default);
        LogUnit.SetTimestampOffset(TimeSpan.Zero); // NtpMachine sets it.
        Mics.UpdateFastCorrected(); // The next test must not read a time cached with the correction of this test.
    }

    #region TrustSource

    [Theory]
    [InlineData("a")]
    [InlineData(null)] // An observation without a value is counted like any other value.
    public void AFixedValueWithoutAnObservationIsNoLongerTrusted(string? fixedValue)
    {// The value stayed fixed after its last observation had left the window, unless another value reached half of the window.
        var source = new TrustSource<string?>(8, 3);
        for (var i = 0; i < 8; i++)
        {
            source.Add(fixedValue);
        }

        Assert.True(source.IsFixed);
        for (var i = 1; i <= 7; i++)
        {// One observation of the fixed value keeps it: a minority of other values does not unfix.
            source.Add($"b{i}");
            Assert.True(source.IsFixed);
            Assert.False(source.IsInconsistent);
        }

        Assert.Equal(fixedValue is not null, source.TryGet(out var value, out var isFixed));
        Assert.Equal(fixedValue, value);
        Assert.True(isFixed);

        source.Add("b8"); // The last observation of the fixed value leaves the window.
        Assert.False(source.IsFixed);
        Assert.True(source.IsInconsistent);
        Assert.False(source.TryGetFixed(out _));
        Assert.Equal(8, source.Count); // The observations are kept.
        Assert.True(source.TryGet(out value, out isFixed));
        Assert.False(isFixed);
        Assert.StartsWith("b", value);

        for (var i = 0; i < 3; i++)
        {// Another value is fixed by the usual rule: the threshold, and half of the window.
            source.Add("c");
            Assert.False(source.IsFixed);
        }

        source.Add("c");
        Assert.True(source.TryGetFixed(out value));
        Assert.Equal("c", value);
    }

    [Fact]
    public async Task ScatteredPortsEndAFixedOutboundPort()
    {// The port stayed fixed, so the node kept reporting that other nodes can reach it directly.
        var stats = this.CreateStats(await this.CreateNetBase(Port));
        var circuit = new RelayCircuit(this.fixture.NetUnit.NetTerminal, true);
        stats.ReportEndpoint(new IPEndPoint(Ipv4, Port));
        for (var i = 0; i < stats.OutboundPort.TrustMinimum; i++)
        {
            stats.OutboundPort.Add(Port);
        }

        stats.Update(circuit);
        Assert.True(stats.OutboundPort.IsFixed);
        Assert.Equal(NodeType.Direct, stats.OwnNodeType);
        Assert.True(stats.IsOpenNode);
        Assert.NotNull(stats.PeerNetNode);

        for (var i = 1; i <= stats.OutboundPort.Capacity + 8; i++)
        {// The computer is behind a symmetric NAT now: every node sees another port.
            stats.OutboundPort.Add(Port + i);
        }

        Assert.False(stats.OutboundPort.IsFixed);
        Assert.True(stats.OutboundPort.IsInconsistent);
        stats.Update(circuit);
        Assert.Equal(NodeType.Symmetric, stats.OwnNodeType);
        Assert.False(stats.IsOpenNode);
        Assert.Null(stats.PeerNetNode);
    }

    #endregion

    #region NtpCorrection

    [Fact]
    public Task ARoundWithoutAnAnswerAsksTheOtherHosts()
        => Undisturbed(async () =>
        {// While a correction was in use, the other hosts were not asked when the two hosts of a round had failed.
            using var server = new NtpServer();
            var correction = CreateLocal(server, 3);
            Assert.True(await TryCorrect(correction));
            Assert.Equal(2, correction.GetTimeOffset().TimeoffsetCount);
            Assert.Equal(2, server.Count);

            // The two hosts that were measured are the fastest, so they are asked first. They fail.
            correction.AddHostnames();
            server.Refuse(2);
            Assert.True(await TryCorrect(correction));
            Assert.Equal(5, server.Count); // The third host was asked in the same call.
            Assert.Equal(1, correction.GetTimeOffset().TimeoffsetCount);

            // No host is due: nothing is asked, and that is not a failure.
            Assert.True(await TryCorrect(correction));
            Assert.Equal(5, server.Count);

            // Every host fails. The caller is told, and the correction of the last round stays in use.
            var offset = correction.GetTimeOffset();
            correction.AddHostnames();
            server.Refuse(int.MaxValue);
            Assert.False(await TryCorrect(correction));
            Assert.Equal(8, server.Count); // Each of the three hosts was asked once.
            Assert.Equal(offset, correction.GetTimeOffset());
            Assert.Same(correction, Time.NtpCorrection);

            // The failed hosts are asked again by the next call.
            server.Refuse(0);
            Assert.True(await TryCorrect(correction));
            Assert.Equal(10, server.Count);
            Assert.Equal(2, correction.GetTimeOffset().TimeoffsetCount);
        });

    [Theory]
    [InlineData(90, 4)] // Within two correction intervals: the measurements still count.
    [InlineData(150, 2)] // Older: only the two hosts that answer now count.
    public Task OnlyRecentMeasurementsAreAveraged(int minutes, int expectedCount)
        => Undisturbed(async () =>
        {// Only the two fastest hosts are asked again each hour. The measurement of another host stayed in the mean for the lifetime of the process, although the clock against which it was taken drifts.
            using var server = new NtpServer();
            var correction = CreateLocal(server, 4);
            Assert.True(await TryCorrect(correction));
            Assert.True(await TryCorrect(correction)); // The hosts that were asked within the hour are skipped, so the other two are measured.
            Assert.Equal(4, server.Count);
            Assert.Equal(4, correction.GetTimeOffset().TimeoffsetCount);
            Assert.InRange(correction.GetTimeOffset().MeanTimeoffset, -1_000, 1_000);

            // Later, the clock of the server differs by four seconds, and two of the hosts are measured again.
            correction.AgeMeasurementsForTest(Mics.FromMinutes(minutes));
            server.OffsetSeconds = 4;
            Assert.True(await TryCorrect(correction));
            Assert.Equal(6, server.Count);
            var (offset, count) = correction.GetTimeOffset();
            Assert.Equal(expectedCount, count);
            var expected = 4_000 * 2 / expectedCount; // Half of the difference with the two old measurements, all of it without them.
            Assert.InRange(offset, expected - 1_000, expected + 500); // A measurement is lower by half of its round trip.
        });

    [Theory]
    [InlineData(-28_800_000, 2, 2)] // The fixed clock has not counted eight hours.
    [InlineData(-900, 1, 4)] // The clocks drift a little.
    public Task MeasurementsFromBeforeASuspensionDoNotCount(long divergence, int askedAgain, int expectedCount)
        => Undisturbed(async () =>
        {// Linux and macOS stop the fixed clock while the computer is suspended. It says that the earlier measurements are recent, so the mean was wrong by half of the suspension.
            NtpCorrection.SetFixedClockDivergenceForTest(() => 0);
            using var server = new NtpServer();
            var correction = CreateLocal(server, 4);
            Assert.True(await TryCorrect(correction));
            Assert.Equal(2, correction.GetTimeOffset().TimeoffsetCount);
            Assert.InRange(correction.GetTimeOffset().MeanTimeoffset, -1_000, 1_000);

            // Ten minutes of running time later. The servers have counted the suspension.
            correction.AgeMeasurementsForTest(Mics.FromMinutes(10));
            NtpCorrection.SetFixedClockDivergenceForTest(() => divergence);
            var suspendedSeconds = (int)(-divergence / 1_000);
            server.OffsetSeconds = suspendedSeconds;
            Assert.True(await TryCorrect(correction));
            Assert.Equal(4, server.Count);
            var (offset, count) = correction.GetTimeOffset();
            Assert.Equal(expectedCount, count);
            Assert.InRange(offset, (suspendedSeconds * 1_000L) - 1_000, (suspendedSeconds * 1_000L) + 1_000);

            // The jump is taken into account once: the next call asks only the hosts that have not answered since.
            Assert.True(await TryCorrect(correction));
            Assert.Equal(askedAgain == 2 ? 6 : 4, server.Count);
            Assert.Equal(4, correction.GetTimeOffset().TimeoffsetCount);
            Assert.InRange(correction.GetTimeOffset().MeanTimeoffset, (suspendedSeconds * 1_000L) - 1_000, (suspendedSeconds * 1_000L) + 1_000);
        });

    [Fact]
    public Task TheCorrectedTimeIsUtcWithAndWithoutACorrection()
        => Undisturbed(async () =>
        {// Without a correction the kind was unspecified, which a conversion takes for local time. It changed to UTC with the first measurement.
            Time.SetNtpCorrection(default!);
            AssertUtc(Time.GetCorrected());

            using var server = new NtpServer();
            var correction = CreateLocal(server, 1);
            Assert.True(await TryCorrect(correction));
            Assert.Same(correction, Time.NtpCorrection);
            AssertUtc(Time.GetCorrected());

            static void AssertUtc(DateTime corrected)
            {
                Assert.Equal(DateTimeKind.Utc, corrected.Kind);
                Assert.Equal(corrected, corrected.ToUniversalTime()); // A conversion does not move the time by the offset of the time zone.
                Assert.EndsWith("Z", corrected.ToString("o", CultureInfo.InvariantCulture));
                Assert.InRange((corrected - DateTime.UtcNow).TotalMinutes, -5, 5);
            }
        });

    #endregion

    #region NtpMachine

    [Fact]
    public Task SafeHoldModeWarnsOnceAndBacksOff()
        => Undisturbed(async () =>
        {// Every run wrote a warning and asked a server: every five seconds, for as long as the node was offline.
            var correction = Create(1, FailingHost, FailingHost + "1");
            await using var host = new MachineHost(this.fixture, correction);
            var interval = host.Handle.GetDefaultInterval();
            Assert.Equal(TimeSpan.FromSeconds(5), interval);

            await host.Handle.RunAsync(); // No host answers.
            Assert.Equal(NtpMachine.State.SafeHoldMode, host.State);
            Assert.Equal(interval, host.Handle.GetTimeUntilRun());
            Assert.Equal(1, host.Log.Count<NtpMachine>(LogLevel.Warning));
            Assert.Equal(0, correction.GetTimeOffset().TimeoffsetCount);

            foreach (var seconds in new[] { 10, 20, 40, 80, 160, 300, 300, })
            {// The time until the next check is doubled, up to five minutes.
                await host.Handle.RunAsync();
                Assert.Equal(NtpMachine.State.SafeHoldMode, host.State);
                Assert.Equal(TimeSpan.FromSeconds(seconds), host.Handle.GetTimeUntilRun());
            }

            Assert.Equal(1, host.Log.Count<NtpMachine>(LogLevel.Warning)); // It is written when the mode is entered, not by each check.

            // A server answers again. The correction follows after the default interval, not after the rest of the five minutes.
            using var server = new NtpServer();
            correction.SetHostnamesForTest([LocalHosts[0]], server.Port);
            var information = host.Log.Count<NtpMachine>(LogLevel.Information);
            await host.Run();
            Assert.Equal(NtpMachine.State.Initial, host.State);
            Assert.Equal(interval, host.Handle.GetTimeUntilRun());
            Assert.Equal(information + 1, host.Log.Count<NtpMachine>(LogLevel.Information));
            Assert.Equal(1, server.Count);

            await host.Run();
            Assert.Equal(NtpMachine.State.Initial, host.State);
            Assert.Equal(TimeSpan.FromHours(1), host.Handle.GetTimeUntilRun());
            Assert.Equal(1, correction.GetTimeOffset().TimeoffsetCount);
            Assert.Same(correction, Time.NtpCorrection);
            Assert.Equal(2, server.Count);
            Assert.Equal(1, host.Log.Count<NtpMachine>(LogLevel.Warning));
        });

    [Fact]
    public Task ARoundWithoutAnAnswerEntersSafeHoldModeAlsoWithACorrection()
        => Undisturbed(async () =>
        {// The machine reported a correction and waited for an hour when every host had failed, because the correction of an earlier round was still there.
            using var server = new NtpServer();
            var correction = CreateLocal(server, 1);
            await using var host = new MachineHost(this.fixture, correction);
            var interval = host.Handle.GetDefaultInterval();
            await host.Run();
            Assert.Equal(NtpMachine.State.Initial, host.State);
            Assert.Equal(TimeSpan.FromHours(1), host.Handle.GetTimeUntilRun());
            var offset = correction.GetTimeOffset();
            Assert.Equal(1, offset.TimeoffsetCount);

            // Within the hour the servers are not asked.
            await host.Run();
            Assert.Equal(NtpMachine.State.Initial, host.State);
            Assert.InRange(host.Handle.GetTimeUntilRun(), TimeSpan.FromMinutes(59), TimeSpan.FromHours(1));
            Assert.Equal(1, server.Count);
            Assert.Equal(0, host.Log.Count<NtpMachine>(LogLevel.Warning));

            // An hour later the host does not answer.
            correction.AgeMeasurementsForTest(Mics.FromMinutes(61));
            correction.LastCorrectedMics -= Mics.FromMinutes(61);
            var lastCorrectedMics = correction.LastCorrectedMics;
            server.Refuse(int.MaxValue);
            await host.Run();
            Assert.Equal(NtpMachine.State.SafeHoldMode, host.State);
            Assert.Equal(lastCorrectedMics, correction.LastCorrectedMics); // The round corrected nothing: an application that is started again now asks the servers at once, and not after an hour.
            Assert.False(correction.TryGetTimeUntilNextCorrection(Mics.GetUtcNow(), out _));
            Assert.Equal(interval, host.Handle.GetTimeUntilRun()); // Not the rest of an hour.
            Assert.Equal(1, host.Log.Count<NtpMachine>(LogLevel.Warning));
            Assert.Equal(2, server.Count);
            Assert.Equal(offset, correction.GetTimeOffset()); // The correction of the last round stays in use.

            await host.Run();
            Assert.Equal(NtpMachine.State.SafeHoldMode, host.State);
            Assert.Equal(interval * 2, host.Handle.GetTimeUntilRun());

            // The server answers again: the machine leaves the mode, and corrects without waiting for the rest of the hour.
            server.Refuse(0);
            await host.Run();
            Assert.Equal(NtpMachine.State.Initial, host.State);
            Assert.Equal(interval, host.Handle.GetTimeUntilRun());
            await host.Run();
            Assert.Equal(NtpMachine.State.Initial, host.State);
            Assert.Equal(TimeSpan.FromHours(1), host.Handle.GetTimeUntilRun());
            Assert.Equal(5, server.Count);
            Assert.Equal(1, correction.GetTimeOffset().TimeoffsetCount);
            Assert.Equal(1, host.Log.Count<NtpMachine>(LogLevel.Warning));
        });

    [Fact]
    public async Task ARoundThatTheTerminationCancelsDoesNotWarn()
    {// The warning is written when the mode is entered, and a round also ends without an answer when the application terminates. That is not a failure of the servers.
        var correction = Create(1, FailingHost);
        await using var host = new MachineHost(this.fixture, correction);
        host.RequestTermination(); // Cancels the token of the machine. The state can still be run by hand.
        await host.Handle.RunAsync();
        Assert.Equal(NtpMachine.State.SafeHoldMode, host.State); // The round was started and ended without an answer.
        Assert.Equal(0, correction.LastCorrectedMics);
        Assert.Equal(0, correction.GetTimeOffset().TimeoffsetCount);
        Assert.Equal(0, host.Log.Count<NtpMachine>(LogLevel.Warning));
    }

    [Fact]
    public Task ARoundThatTheTerminationCancelsIsNotANewCorrection()
        => Undisturbed(async () =>
        {// The round ended without a failure, and the older correction was taken for its result. An application that stored it did not ask the servers for an hour after the next start, and one that always ends that early never corrected its clock again.
            using var server = new NtpServer();
            var correction = CreateLocal(server, 1);
            await using var host = new MachineHost(this.fixture, correction);
            await host.Run();
            var offset = correction.GetTimeOffset();
            Assert.Equal(1, offset.TimeoffsetCount);

            correction.AgeMeasurementsForTest(Mics.FromMinutes(61));
            correction.LastCorrectedMics -= Mics.FromMinutes(61);
            var lastCorrectedMics = correction.LastCorrectedMics;
            host.RequestTermination();
            await host.Handle.RunAsync();
            Assert.Equal(NtpMachine.State.Initial, host.State);
            Assert.Equal(1, server.Count);
            Assert.Equal(lastCorrectedMics, correction.LastCorrectedMics);
            Assert.False(correction.TryGetTimeUntilNextCorrection(Mics.GetUtcNow(), out _));
            Assert.Equal(offset, correction.GetTimeOffset()); // It stays in use.
            Assert.Equal(0, host.Log.Count<NtpMachine>(LogLevel.Warning));
        });

    [Fact]
    public async Task SafeHoldModeEnteredFromOutsideStartsWithTheDefaultInterval()
    {// The interval of the checks is set when the machine enters the mode by itself. A mode that is entered through the handle has no interval yet, and a time of zero until the next check would run the state with each pass of the timer.
        var correction = Create(1, FailingHost);
        await using var host = new MachineHost(this.fixture, correction);
        var interval = host.Handle.GetDefaultInterval();
        Assert.Equal(ChangeStateResult.Success, host.Handle.ChangeState(NtpMachine.State.SafeHoldMode));

        await host.Handle.RunAsync(); // No host answers.
        Assert.Equal(NtpMachine.State.SafeHoldMode, host.State);
        Assert.Equal(interval, host.Handle.GetTimeUntilRun());

        await host.Handle.RunAsync();
        Assert.Equal(NtpMachine.State.SafeHoldMode, host.State);
        Assert.Equal(interval * 2, host.Handle.GetTimeUntilRun());
    }

    #endregion

    #region IdFileLogger

    [Fact]
    public async Task StartupClearsOnlyTheFilesThatTheLoggerWrote()
    {// Every name with a hexadecimal number was taken for a file of the logger, and deleted through the name that the logger builds from the number.
        var directory = NewDirectoryPath();
        Directory.CreateDirectory(directory);
        try
        {
            string[] own =
            [
                Path.Combine(directory, "log0001.txt"),
                Path.Combine(directory, "log20261340.txt"), // Eight digits that are not a date.
                Path.Combine(directory, "logFFFFFFFFFFFFFFFF.txt"), // The id -1.
            ];
            string[] foreign =
            [
                Path.Combine(directory, "log20261225.txt"), // The daily file of FileLogOutput, which has the same default path.
                Path.Combine(directory, "log00ab.txt"), // Lower case. A file system that ignores the case finds it under the name of the id 0xAB.
                Path.Combine(directory, "log1.txt"), // Less than four digits.
            ];
            foreach (var x in own.Concat(foreign))
            {
                await File.WriteAllTextAsync(x, "text", TestContext.Current.CancellationToken);
            }

            using var worker = this.NewWorker(new() { FilePath = Path.Combine(directory, "log.txt"), ClearLogsAtStartup = true, });
            await worker.Sync();
            Assert.All(own, x => Assert.False(File.Exists(x)));
            Assert.All(foreign, x => Assert.True(File.Exists(x)));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ForeignFilesDoNotUseTheCapacityOfTheLogger()
    {// A foreign name became a stream without a file, and a file of the logger was deleted to make room for it.
        var directory = NewDirectoryPath();
        Directory.CreateDirectory(directory);
        try
        {
            var options = new IdFileLoggerOptions { FilePath = Path.Combine(directory, "log.txt"), };
            var own = Enumerable.Range(1, options.MaxStreamCapacity).Select(x => Path.Combine(directory, $"log{x:X4}.txt")).ToArray();
            string[] foreign = [Path.Combine(directory, "logA1.txt"), Path.Combine(directory, "logB2.txt"), Path.Combine(directory, "logC3.txt"),];
            foreach (var x in own.Concat(foreign))
            {
                await File.WriteAllTextAsync(x, "text", TestContext.Current.CancellationToken);
            }

            using var worker = this.NewWorker(options);
            await worker.Sync();
            Assert.All(own, x => Assert.True(File.Exists(x)));
            Assert.All(foreign, x => Assert.True(File.Exists(x)));

            // The files of the logger still count: a new id takes the place of one of them.
            var added = Path.Combine(directory, $"log{options.MaxStreamCapacity + 1:X4}.txt");
            this.Add(worker, options.MaxStreamCapacity + 1, "message");
            Assert.Equal(1, await worker.Flush(false));
            Assert.Contains("message", await File.ReadAllTextAsync(added, TestContext.Current.CancellationToken));
            Assert.Equal(options.MaxStreamCapacity - 1, own.Count(File.Exists));
            Assert.All(foreign, x => Assert.True(File.Exists(x)));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // The scan fails. It must not be repeated after the first write either.
    public async Task TheFirstFlushScansBeforeItWrites(bool directoryExists)
    {// The worker scans the directory when it starts on its own thread. A flush that came first wrote the files of this session, and the scan cleared them.
        var directory = NewDirectoryPath();
        var path = Path.Combine(directory, "log0001.txt");
        var old = Path.Combine(directory, "log0002.txt");
        try
        {
            if (directoryExists)
            {
                Directory.CreateDirectory(directory);
                await File.WriteAllTextAsync(old, "old", TestContext.Current.CancellationToken);
            }

            using var worker = this.NewWorker(new() { FilePath = Path.Combine(directory, "log.txt"), ClearLogsAtStartup = true, });
            this.Add(worker, 1, "first");
            Assert.Equal(1, await worker.Flush(false));
            Assert.False(File.Exists(old)); // The flush has cleared the files of the earlier session before it wrote.
            Assert.Contains("first", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));

            await worker.Sync(); // The worker starts now.
            Assert.Contains("first", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));

            this.Add(worker, 1, "second");
            Assert.Equal(1, await worker.Flush(false));
            var lines = await File.ReadAllLinesAsync(path, TestContext.Current.CancellationToken);
            Assert.Equal(2, lines.Length);
            Assert.Contains("first", lines[0]);
            Assert.Contains("second", lines[1]);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }

    [Fact]
    public async Task FilesOfEarlierSessionsMakeRoomBeforeTheFilesOfThisSession()
    {// A scan after the first flush queued the old files behind the streams of this session, so the files of this session were deleted first.
        var directory = NewDirectoryPath();
        Directory.CreateDirectory(directory);
        try
        {
            string[] old = [Path.Combine(directory, "log0002.txt"), Path.Combine(directory, "log0003.txt"),];
            foreach (var x in old)
            {
                await File.WriteAllTextAsync(x, "old", TestContext.Current.CancellationToken);
            }

            using var worker = this.NewWorker(new() { FilePath = Path.Combine(directory, "log.txt"), MaxStreamCapacity = 2, });
            this.Add(worker, 1, "first");
            Assert.Equal(1, await worker.Flush(false));
            await worker.Sync(); // The worker starts now.
            Assert.Contains("first", await File.ReadAllTextAsync(Path.Combine(directory, "log0001.txt"), TestContext.Current.CancellationToken));
            Assert.Equal(1, old.Count(File.Exists));

            this.Add(worker, 4, "second");
            Assert.Equal(1, await worker.Flush(false));
            Assert.Contains("first", await File.ReadAllTextAsync(Path.Combine(directory, "log0001.txt"), TestContext.Current.CancellationToken));
            Assert.Contains("second", await File.ReadAllTextAsync(Path.Combine(directory, "log0004.txt"), TestContext.Current.CancellationToken));
            Assert.Equal(0, old.Count(File.Exists));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task OutputDoesNotAllocateForAnEvent()
    {// Every event was copied into a new object, which was queued twice.
        const int Warmup = 8_000;
        const int Count = 1_000;
        const int Rounds = 3;
        var directory = NewDirectoryPath();
        var path = Path.Combine(directory, "log0001.txt");
        var options = new IdFileLoggerOptions { FilePath = Path.Combine(directory, "log.txt"), };
        var logger = new IdFileLogger<IdFileLoggerOptions>(this.fixture.NetUnit.ServiceProvider.GetRequiredService<ExecutionRoot>(), this.logUnit, this.logUnit.RootLogService, options);
        try
        {
            var logEvent = this.NewEvent(1, "message");
            for (var i = 0; i < Warmup; i++)
            {// The queue grows to the size that it keeps, and the code is compiled.
                logger.Output(logEvent);
            }

            await logger.FlushAsync(false);

            var allocated = long.MaxValue;
            for (var round = 0; round < Rounds; round++)
            {// The smallest of three rounds counts, because the queue can still grow when the worker has taken events out of it during the warm-up.
                allocated = Math.Min(allocated, Measure());
                await logger.FlushAsync(false);
            }

            Assert.InRange(allocated, 0, Count * 16); // The object took 72 bytes for each event.

            // The events were queued, not dropped.
            await logger.FlushAsync(true);
            Assert.Equal(Warmup + (Rounds * Count), File.ReadLines(path).Count(x => x.Contains("message")));

            long Measure()
            {// On one thread, without an await.
                var before = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < Count; i++)
                {
                    logger.Output(logEvent);
                }

                return GC.GetAllocatedBytesForCurrentThread() - before;
            }
        }
        finally
        {
            await logger.FlushAsync(true); // Ends the worker, so that nothing is written after the directory was deleted.
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }

    #endregion

    #region NetHelper

    [Fact]
    public void TheLoopbackAddressIsNotAStaticIpv6Address()
    {// The loopback interface is up, and ::1 is neither link-local nor site-local. The IPv6 socket was bound to it, so IPv6 did not work for the process.
        var global = IPAddress.Parse("2001:4860:4860::8844");
        Assert.False(NetHelper.IsStaticIpv6Address(IPAddress.IPv6Loopback, SuffixOrigin.WellKnown));
        Assert.False(NetHelper.IsStaticIpv6Address(IPAddress.IPv6Loopback, SuffixOrigin.Manual));
        Assert.True(NetHelper.IsStaticIpv6Address(global, SuffixOrigin.Manual));
        Assert.True(NetHelper.IsStaticIpv6Address(global, SuffixOrigin.OriginDhcp));
        Assert.True(NetHelper.IsStaticIpv6Address(global, SuffixOrigin.LinkLayerAddress));
        Assert.True(NetHelper.IsStaticIpv6Address(IPAddress.Parse("fd00::1"), SuffixOrigin.Manual)); // A unique local address is accepted as before.

        // What was excluded before.
        Assert.False(NetHelper.IsStaticIpv6Address(global, SuffixOrigin.Random)); // A temporary address
        Assert.False(NetHelper.IsStaticIpv6Address(IPAddress.Parse("fe80::1"), SuffixOrigin.LinkLayerAddress));
        Assert.False(NetHelper.IsStaticIpv6Address(IPAddress.Parse("fec0::1"), SuffixOrigin.Manual));
        Assert.False(NetHelper.IsStaticIpv6Address(Ipv4, SuffixOrigin.Manual));
        Assert.False(NetHelper.IsStaticIpv6Address(IPAddress.Loopback, SuffixOrigin.WellKnown));

        if (OperatingSystem.IsWindows() && NetHelper.TryGetStaticIpv6Address(out var address))
        {// Whatever the interfaces of this computer are, the address is one that other hosts can reach.
            Assert.Equal(AddressFamily.InterNetworkV6, address.AddressFamily);
            Assert.False(IPAddress.IsLoopback(address));
        }
    }

    #endregion

    private static string NewDirectoryPath()
        => Path.Combine(AppContext.BaseDirectory, $"logs-{Guid.NewGuid():N}");

    private static NtpCorrection Create(int port, params string[] hostNames)
    {
        var correction = new NtpCorrection(default!);
        correction.SetHostnamesForTest(hostNames, port);
        return correction;
    }

    private static NtpCorrection CreateLocal(NtpServer server, int hosts)
    {
        var hostNames = LocalHosts[..hosts];
        Assert.All(hostNames, x => Assert.Equal(IPAddress.Loopback, IPAddress.Parse(x))); // Otherwise the name would be resolved.
        return Create(server.Port, hostNames);
    }

    private static async Task<bool> TryCorrect(NtpCorrection correction)
    {
        var started = Stopwatch.GetTimestamp();
        var answered = await correction.TryCorrect(TestContext.Current.CancellationToken);
        ThrowIfLate(started);
        return answered;
    }

    private static void ThrowIfLate(long started)
    {// No test lets the server drop a request, so an exchange only waits for its timeout when the computer is loaded. The host has failed then, which the scenario does not expect.
        if (Stopwatch.GetElapsedTime(started) > LateAnswer)
        {
            throw new LateAnswerException();
        }
    }

    private static async Task Undisturbed(Func<Task> scenario)
    {// Repeats a scenario in which the local server answered too late.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await scenario();
                return;
            }
            catch (LateAnswerException) when (attempt < MaxAttempts)
            {
            }
        }
    }

    private async Task<NetBase> CreateNetBase(int port)
    {
        var context = this.fixture.NetUnit.ServiceProvider.GetRequiredService<UnitContext>();
        var netBase = new NetBase(context, this.logUnit, this.logUnit.RootLogService);
        netBase.SetOptions(new() { NodeList = string.Empty, Port = port });
        await netBase.PrepareAsync(context, TestContext.Current.CancellationToken);
        return netBase;
    }

    private NetStats CreateStats(NetBase netBase)
        => new(this.fixture.NetUnit.ServiceProvider.GetRequiredService<ILogger<NetStats>>(), netBase, new(netBase));

    private IdFileLoggerWorker NewWorker(IdFileLoggerOptions options)
        => new(this.fixture.NetUnit.NetTerminal.ExecutionGroup, this.logUnit.RootLogService, options); // Not started: the tests flush it.

    private LogEvent NewEvent(long id, string message)
        => new(this.logUnit.RootLogService, typeof(TimeLoggingFixTest), LogLevel.Information, id, message);

    private void Add(IdFileLoggerWorker worker, long id, string message)
        => worker.Add(this.NewEvent(id, message));

    private sealed class LateAnswerException : Exception
    {
        public LateAnswerException()
            : base("An exchange with the local time server took too long in every attempt.")
        {
        }
    }

    private sealed class LogCollector : ILogOutput
    {// The only log output of the unit of a test. It keeps the events, so that the test can count what the library wrote.
        private readonly Lock lockObject = new();
        private readonly List<LogEvent> events = new();

        public void Output(LogEvent logEvent)
        {
            using (this.lockObject.EnterScope())
            {
                this.events.Add(logEvent);
            }
        }

        public int Count<TLogSource>(LogLevel logLevel)
        {
            using (this.lockObject.EnterScope())
            {
                return this.events.Count(x => x.LogSourceType == typeof(TLogSource) && x.LogLevel == logLevel);
            }
        }
    }

    private sealed class MachineRoot(ExecutionRoot root) : BigMachineBase(root)
    {// A root without generated controls: the machine is created through the manual control.
        public override MachineControl[] GetControls()
            => [this.ManualControl];
    }

    private sealed class MachineProvider(Func<NtpMachine> create, IServiceProvider? previous) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(NtpMachine) ? create() : previous?.GetService(serviceType);
    }

    private sealed class MachineHost : IAsyncDisposable
    {// NtpMachine without a timer: the test runs each state by hand, and reads the time that the machine sets for its next run.
        private readonly UnitProduct product;

        public MachineHost(NetFixture fixture, NtpCorrection correction)
        {
            this.product = new UnitBuilder()
                .Configure(context =>
                {
                    context.AddSingleton<LogCollector>();
                    context.ClearLogOutputResolvers();
                    context.AddLogOutputResolver(x => x.SetOutput<LogCollector>());
                })
                .Build();

            var services = this.product.Context.ServiceProvider;
            this.Log = services.GetRequiredService<LogCollector>();
            var logger = services.GetRequiredService<ILogger<NtpMachine>>();

            // The machine is created by the service provider of the serializer, which is only replaced for the creation.
            var previous = GetSerializerProvider();
            TinyhandSerializer.ServiceProvider = new MachineProvider(() => new(logger, fixture.NetUnit.NetBase, fixture.NetUnit, correction), previous);
            try
            {
                var root = new MachineRoot(this.product.Context.ExecutionRoot); // Not started
                this.Handle = (Machine.MachineHandle<NtpMachine.State>)root.ManualControl.GetOrCreate<NtpMachine>();
            }
            finally
            {
                TinyhandSerializer.ServiceProvider = previous!; // Without a provider, the property is as it was: not set.
            }
        }

        public LogCollector Log { get; }

        public Machine.MachineHandle<NtpMachine.State> Handle { get; }

        public NtpMachine.State State
        {
            get
            {
                Assert.True(this.Handle.TryGetState(out var state)); // An exception in a state method terminates the machine.
                return state;
            }
        }

        public async Task Run()
        {// A run in which the local server is asked.
            var started = Stopwatch.GetTimestamp();
            await this.Handle.RunAsync();
            ThrowIfLate(started);
        }

        public void RequestTermination()
            => this.product.Context.ExecutionRoot.RequestTermination();

        public async ValueTask DisposeAsync()
        {
            var root = this.product.Context.ExecutionRoot;
            root.RequestTermination();
            await root.WaitForTerminationAsync(TimeSpan.FromSeconds(5));
            switch (this.product.Context.ServiceProvider)
            {// The services of the unit of this test.
                case IAsyncDisposable x:
                    await x.DisposeAsync();
                    break;

                case IDisposable x:
                    x.Dispose();
                    break;
            }
        }

        private static IServiceProvider? GetSerializerProvider()
        {
            try
            {
                return TinyhandSerializer.ServiceProvider;
            }
            catch (TinyhandException)
            {// No test has set a provider yet, and the property throws without one.
                return default;
            }
        }
    }

    private sealed class NtpServer : IDisposable
    {// A local time server. It answers with the time of the request plus an offset, or it refuses a number of requests with a kiss-o'-death packet, which the client takes for a failure at once.
        private readonly UdpClient udp = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly CancellationTokenSource cancellation = new();
        private int count;
        private int offsetSeconds;
        private int refusals;

        public NtpServer()
        {
            _ = this.Process();
        }

        public int Port => ((IPEndPoint)this.udp.Client.LocalEndPoint!).Port;

        public int Count => Volatile.Read(ref this.count);

        public int OffsetSeconds
        {
            get => Volatile.Read(ref this.offsetSeconds);
            set => Volatile.Write(ref this.offsetSeconds, value);
        }

        public void Refuse(int requests)
            => Volatile.Write(ref this.refusals, requests);

        public void Dispose()
        {
            this.cancellation.Cancel();
            this.udp.Dispose();
            this.cancellation.Dispose();
        }

        private async Task Process()
        {
            var cancellationToken = this.cancellation.Token;
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var request = await this.udp.ReceiveAsync(cancellationToken);
                    var refuse = Volatile.Read(ref this.refusals) > 0;
                    if (refuse)
                    {
                        Interlocked.Decrement(ref this.refusals);
                    }

                    var response = new byte[48];
                    response[0] = 0x1c; // Version 3, server.
                    response[1] = (byte)(refuse ? 0 : 1); // Stratum 0 is a kiss-o'-death packet.
                    var transmitted = BinaryPrimitives.ReadUInt64BigEndian(request.Buffer.AsSpan(40));
                    var time = transmitted + ((ulong)this.OffsetSeconds << 32);
                    BinaryPrimitives.WriteUInt64BigEndian(response.AsSpan(24), transmitted);
                    BinaryPrimitives.WriteUInt64BigEndian(response.AsSpan(32), time);
                    BinaryPrimitives.WriteUInt64BigEndian(response.AsSpan(40), time);
                    Interlocked.Increment(ref this.count); // Before the answer, so that the client does not read an old count.
                    await this.udp.SendAsync(response, request.RemoteEndPoint, cancellationToken);
                }
                catch (SocketException)
                {// A client has already closed its socket.
                }
                catch
                {
                    return;
                }
            }
        }
    }
}
