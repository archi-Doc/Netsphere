// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Reflection;
using System.Text;
using Arc.Threading;
using Arc.Unit;
using Microsoft.Extensions.DependencyInjection;
using Netsphere.Logging;
using Xunit;

namespace xUnitTest.NetsphereTest;

[Collection(NetFixtureCollection.Name)]
public class CryptoMiscAuditLoggerTest
{
    private readonly NetFixture fixture;
    private readonly LogUnit logUnit;

    public CryptoMiscAuditLoggerTest(NetFixture fixture)
    {
        this.fixture = fixture;
        this.logUnit = fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>();
    }

    [Fact]
    public async Task LogEventsSurviveAFailedWrite()
    {
        var directory = NewDirectoryPath();
        var path = Path.Combine(directory, "log0001.txt");
        try
        {
            using var worker = this.NewWorker(new() { FilePath = Path.Combine(directory, "log.txt"), });
            Directory.CreateDirectory(path); // A directory with the name of the log file makes the write fail.
            this.Add(worker, 1, "kept");
            Assert.Equal(1, await worker.Flush(false));
            Directory.Delete(path);

            // The text is written by the next flush, also when there is no new event.
            Assert.Equal(0, await worker.Flush(false));
            Assert.Contains("kept", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));

            this.Add(worker, 1, "next");
            Assert.Equal(1, await worker.Flush(false));
            Assert.Equal(0, await worker.Flush(false));
            var lines = await File.ReadAllLinesAsync(path, TestContext.Current.CancellationToken);
            Assert.Equal(2, lines.Length); // Written once
            Assert.Contains("kept", lines[0]);
            Assert.Contains("next", lines[1]);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task APartialWriteIsNotRepeated()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("The lock of a file region is advisory on other systems.");
            return;
        }

        var directory = NewDirectoryPath();
        var path = Path.Combine(directory, "log0001.txt");
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllTextAsync(path, string.Empty, TestContext.Current.CancellationToken);
            using var worker = this.NewWorker(new() { FilePath = Path.Combine(directory, "log.txt"), });
            this.Add(worker, 1, "begin" + new string('a', 50_000) + "end");
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {// Only the beginning of the text can be written.
                stream.Lock(8_192, 1_000_000);
                Assert.Equal(1, await worker.Flush(false));
                stream.Unlock(8_192, 1_000_000);
            }

            Assert.Equal(0, await worker.Flush(false));
            var text = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
            Assert.Equal(text.IndexOf("begin", StringComparison.Ordinal), text.LastIndexOf("begin", StringComparison.Ordinal));
            Assert.Contains("aend", text);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task AnInvalidFormatDoesNotLoseEvents()
    {
        var directory = NewDirectoryPath();
        var options = new IdFileLoggerOptions
        {
            FilePath = Path.Combine(directory, "log.txt"),
            FormatterOptions = new SimpleLogFormatterOptions(false) with { EventIdFormat = "Q", }, // Not a format of an integer
        };

        Directory.CreateDirectory(directory);
        try
        {
            Assert.Throws<FormatException>(() => new SimpleLogFormatter(options.FormatterOptions).Format(new StringBuilder(), this.NewEvent(1, "event")));

            using var worker = this.NewWorker(options);
            this.Add(worker, 1, "first");
            this.Add(worker, 1, "second");
            Assert.Null(await Record.ExceptionAsync(() => worker.Flush(false)));
            var lines = await File.ReadAllLinesAsync(Path.Combine(directory, "log0001.txt"), TestContext.Current.CancellationToken);
            Assert.Equal(2, lines.Length);
            Assert.EndsWith("first", lines[0]);
            Assert.EndsWith("second", lines[1]);

            // The worker still works.
            this.Add(worker, 1, "third");
            Assert.Equal(1, await worker.Flush(false));
            Assert.Contains("third", await File.ReadAllTextAsync(Path.Combine(directory, "log0001.txt"), TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task TerminationWritesEveryQueuedEvent()
    {
        const int Count = 25_000; // More than two batches
        var directory = NewDirectoryPath();
        Directory.CreateDirectory(directory);
        try
        {
            using var worker = this.NewWorker(new() { FilePath = Path.Combine(directory, "log.txt"), });
            for (var i = 0; i < Count; i++)
            {
                this.Add(worker, (i % 3) + 1, "message");
            }

            Assert.True(worker.CanContinue);
            Assert.Equal(Count, await worker.Flush(true));
            Assert.False(worker.CanContinue); // Termination was requested.
            Assert.Equal(0, worker.Count);

            var lines = 0;
            for (var id = 1; id <= 3; id++)
            {
                lines += File.ReadLines(Path.Combine(directory, $"log{id:X4}.txt")).Count(x => x.Contains("message"));
            }

            Assert.Equal(Count, lines);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task AnUnlimitedQueueIsWrittenCompletelyOnTermination()
    {
        const int Count = 25_000;
        var directory = NewDirectoryPath();
        Directory.CreateDirectory(directory);
        var options = new IdFileLoggerOptions { FilePath = Path.Combine(directory, "log.txt"), MaxQueueLength = 0, };
        var logger = new IdFileLogger<IdFileLoggerOptions>(this.fixture.NetUnit.ServiceProvider.GetRequiredService<ExecutionRoot>(), this.logUnit, this.logUnit.RootLogService, options);
        try
        {
            for (var i = 0; i < Count; i++)
            {
                logger.Output(this.NewEvent((i % 3) + 1, "message"));
            }

            // The worker is running and may have written a part before, so the number of written events is not checked.
            await logger.FlushAsync(true);

            var lines = 0;
            for (var id = 1; id <= 3; id++)
            {
                lines += File.ReadLines(Path.Combine(directory, $"log{id:X4}.txt")).Count(x => x.Contains("message"));
            }

            Assert.Equal(Count, lines);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task AFlushWithoutTerminationWritesOneBatch()
    {
        var maxFlush = (int)typeof(IdFileLoggerWorker).GetField("MaxFlush", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;
        var directory = NewDirectoryPath();
        Directory.CreateDirectory(directory);
        try
        {
            using var worker = this.NewWorker(new() { FilePath = Path.Combine(directory, "log.txt"), });
            for (var i = 0; i < maxFlush + 5; i++)
            {
                this.Add(worker, 1, "message");
            }

            Assert.Equal(maxFlush, await worker.Flush(false));
            Assert.True(worker.CanContinue);
            Assert.Equal(5, worker.Count);
            Assert.Equal(5, await worker.Flush(false));
            Assert.Equal(maxFlush + 5, File.ReadLines(Path.Combine(directory, "log0001.txt")).Count());
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task TextThatCannotBeWrittenIsLimited()
    {
        var maxPendingLength = (int)typeof(IdFileLoggerWorker).GetField("MaxPendingLength", BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;
        var directory = NewDirectoryPath();
        var path = Path.Combine(directory, "log0001.txt");
        try
        {
            using var worker = this.NewWorker(new() { FilePath = Path.Combine(directory, "log.txt"), });
            Directory.CreateDirectory(path);
            this.Add(worker, 1, new string('a', maxPendingLength)); // The formatted text is longer than the limit.
            Assert.Equal(1, await worker.Flush(false));
            Directory.Delete(path);

            this.Add(worker, 1, "next");
            Assert.Equal(1, await worker.Flush(false));
            var lines = await File.ReadAllLinesAsync(path, TestContext.Current.CancellationToken);
            Assert.Single(lines);
            Assert.Contains("next", lines[0]);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task TerminationDoesNotKeepTextThatCannotBeWritten()
    {
        var directory = NewDirectoryPath();
        var path = Path.Combine(directory, "log0001.txt");
        try
        {
            using var worker = this.NewWorker(new() { FilePath = Path.Combine(directory, "log.txt"), });
            Directory.CreateDirectory(path);
            this.Add(worker, 1, "lost");
            Assert.Equal(1, await worker.Flush(true));
            Assert.False(worker.CanContinue);
            Directory.Delete(path);

            Assert.Equal(0, await worker.Flush(false));
            Assert.False(File.Exists(path));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task AnEvictedStreamDoesNotWriteItsKeptText()
    {
        var directory = NewDirectoryPath();
        var path = Path.Combine(directory, "log0001.txt");
        try
        {
            using var worker = this.NewWorker(new() { FilePath = Path.Combine(directory, "log.txt"), MaxStreamCapacity = 1, });
            Directory.CreateDirectory(path);
            this.Add(worker, 1, "evicted");
            Assert.Equal(1, await worker.Flush(false)); // Kept

            this.Add(worker, 2, "second"); // The stream of the first id is removed.
            Assert.Equal(1, await worker.Flush(false));
            Directory.Delete(path);

            Assert.Equal(0, await worker.Flush(false));
            Assert.False(File.Exists(path)); // Its file was deleted, and must not be created again.
            Assert.Contains("second", await File.ReadAllTextAsync(Path.Combine(directory, "log0002.txt"), TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    private static string NewDirectoryPath()
        => Path.Combine(AppContext.BaseDirectory, $"logs-{Guid.NewGuid():N}");

    private IdFileLoggerWorker NewWorker(IdFileLoggerOptions options)
        => new(this.fixture.NetUnit.NetTerminal.ExecutionGroup, this.logUnit.RootLogService, options); // Not started: the tests flush it.

    private LogEvent NewEvent(long id, string message)
        => new(this.logUnit.RootLogService, typeof(CryptoMiscAuditLoggerTest), LogLevel.Information, id, message);

    private void Add(IdFileLoggerWorker worker, long id, string message)
        => worker.Add(new(this.NewEvent(id, message)));
}
