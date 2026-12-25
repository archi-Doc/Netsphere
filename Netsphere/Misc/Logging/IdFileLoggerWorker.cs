// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections.Concurrent;
using System.Text;

namespace Netsphere.Logging;

internal partial class IdFileLoggerWorker : TaskCore
{
    private const int MaxFlush = 10_000;
    private const int MaxPendingLength = 2 * 1024 * 1024; // Characters (4 MB) that a stream keeps while its file cannot be written.
    private const int MaxIdleCapacity = 64 * 1024; // Characters. A larger buffer is released after it was written.

    [ValueLinkObject]
    private partial class Stream
    {
        [Link(Type = ChainType.QueueList, Name = "LimitQueue", Primary = true)]
        public Stream(IdFileLoggerWorker worker, long id)
        {
            this.worker = worker;
            this.Id = id;
            this.FilePath = this.worker.basePath + this.Id.ToString("X4") + this.worker.baseExtension;
        }

        public void Enqueue(IdFileLoggerWork work)
            => this.queue.Enqueue(work);

        public async Task Flush(bool terminate)
        {
            if (this.queue.Count == 0 && this.pending.Length == 0)
            {
                return;
            }

            var sb = this.pending; // It still holds the text of a failed write.
            while (this.queue.TryDequeue(out var work))
            {
                try
                {
                    this.worker.formatter.Format(sb, work.LogEvent);
                }
                catch
                {// An invalid format string. Complete the line with the message, so that neither this event nor the following ones are lost.
                    sb.Append(work.LogEvent.Message);
                }

                sb.Append(Environment.NewLine);
            }

            var written = false;
            try
            {
                if (Path.GetDirectoryName(this.FilePath) is { } directory)
                {
                    Directory.CreateDirectory(directory);
                }

                written = await PathHelper.TryAppendAllBytesAsync(this.FilePath, Encoding.UTF8.GetBytes(sb.ToString())).ConfigureAwait(false); // Restores the length of the file if the write fails halfway, so the text can be written again.
            }
            catch
            {
            }

            if (!written && !terminate && sb.Length <= MaxPendingLength)
            {// The file is probably in use by another program. Keep the text for the next flush, unless the worker terminates or the text grows too large.
                return;
            }

            if (sb.Capacity > MaxIdleCapacity)
            {
                this.pending = new();
            }
            else
            {
                sb.Clear();
            }
        }

        public void DeleteFile()
        {
            try
            {
                File.Delete(this.FilePath);
            }
            catch
            {
            }
        }

        [Link(Type = ChainType.Ordered)]
        public long Id { get; private set; }

        public string FilePath { get; private set; }

        private IdFileLoggerWorker worker;
        private Queue<IdFileLoggerWork> queue = new();
        private StringBuilder pending = new();
    }

    public IdFileLoggerWorker(ExecutionGroup parent, ILogService logService, IdFileLoggerOptions options)
        : base(parent, Process, ExecutionCoreOptions.DelayedStart)
    {
        this.logger = logService.GetLogger<IdFileLoggerWorker>();
        this.options = options;
        this.formatter = new(options.FormatterOptions);

        var fileName = Path.GetFileName(options.FilePath);
        var fullPath = options.FilePath;
        var idx = fileName.LastIndexOf('.');
        if (idx >= 0)
        {
            idx += fullPath.Length - fileName.Length;
            this.basePath = fullPath.Substring(0, idx);
            this.baseExtension = fullPath.Substring(idx);
        }
        else
        {
            this.basePath = fullPath;
            this.baseExtension = string.Empty;
        }

        this.baseFile = Path.GetFileName(this.basePath);
    }

    public static async Task Process(object? obj)
    {
        var worker = (IdFileLoggerWorker)obj!;

        await worker.Sync().ConfigureAwait(false);
        while (await worker.TryDelay(1_000).ConfigureAwait(false))
        {
            await worker.TryFlush().ConfigureAwait(false);
        }

        await worker.TryFlush().ConfigureAwait(false);
    }

    public void Add(IdFileLoggerWork work)
    {
        this.queue.Enqueue(work);
    }

    public async Task Sync()
    {
        var directory = Path.GetDirectoryName(this.basePath);
        if (directory == null)
        {
            return;
        }

        await this.semaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var x in Directory.EnumerateFiles(directory, this.baseFile + "*" + this.baseExtension, SearchOption.TopDirectoryOnly))
            {
                var fileName = Path.GetFileName(x);
                var idLength = fileName.Length - this.baseFile.Length - this.baseExtension.Length;
                if (idLength < 0)
                {
                    continue;
                }

                var idString = fileName.Substring(this.baseFile.Length, idLength);
                if (long.TryParse(idString, System.Globalization.NumberStyles.HexNumber, null, out var id))
                {
                    var stream = this.goshujin.IdChain.FindFirst(id);
                    if (stream == null)
                    {// New
                        stream = new Stream(this, id);
                        this.goshujin.Add(stream);
                    }
                }
            }

            var capacity = this.options.ClearLogsAtStartup ? 0 : this.options.MaxStreamCapacity;
            this.LimitStream(capacity);
        }
        catch
        {
        }
        finally
        {
            this.semaphore.Release();
        }
    }

    public async Task<int> Flush(bool terminate)
    {
        await this.semaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            var count = 0;

            // On termination, write all events that are queued now, not only one batch. The number is fixed here, so that threads which keep logging cannot keep the flush alive.
            var max = terminate ? Math.Max(this.queue.Count, MaxFlush) : MaxFlush;
            while (count < max && this.queue.TryDequeue(out var work))
            {
                count++;

                var id = work.LogEvent.EventId;
                var stream = this.goshujin.IdChain.FindFirst(id);
                if (stream == null)
                {// New
                    stream = new Stream(this, id);
                    this.goshujin.Add(stream);
                }
                else
                {// Move to the tail of the limit queue so that eviction is least-recently-used; otherwise an active id that was created early is deleted.
                    stream.Goshujin = null;
                    stream.Goshujin = this.goshujin;
                }

                stream.Enqueue(work);

                if (count % MaxFlush == 0 && count < max)
                {// Write each full batch before the next one is taken, to limit the memory in use.
                    await this.FlushStreams(terminate).ConfigureAwait(false);
                }
            }

            await this.FlushStreams(terminate).ConfigureAwait(false);

            if (!terminate)
            {// Limit log capacity
                /*this.limitLogCount += count;
                var now = DateTime.UtcNow;
                if (now - this.limitLogTime > TimeSpan.FromMinutes(10) ||
                    this.limitLogCount >= LimitLogThreshold)
                {
                    this.limitLogTime = now;
                    this.limitLogCount = 0;

                    this.LimitLogs();
                }*/
            }

            return count;
        }
        finally
        {
            this.semaphore.Release();
            if (terminate)
            {// The worker must terminate even if the flush fails.
                this.RequestTermination();
            }
        }
    }

    private async Task TryFlush()
    {
        try
        {
            await this.Flush(false).ConfigureAwait(false);
        }
        catch
        {// A failed flush must not end the worker, because no later event would be written.
        }
    }

    private async Task FlushStreams(bool terminate)
    {
        // Limit stream
        this.LimitStream(this.options.MaxStreamCapacity);

        // Flush
        foreach (var x in this.goshujin)
        {
            await x.Flush(terminate).ConfigureAwait(false);
        }
    }

    private void LimitStream(int capacity)
    {
        while (this.goshujin.LimitQueueChain.Count > capacity)
        {
            var stream = this.goshujin.LimitQueueChain.Peek();
            stream.DeleteFile();
            stream.Goshujin = null;
        }
    }

    /*private string GetCurrentPath()
        => this.basePath + DateTime.Now.ToString("yyyyMMdd") + this.baseExtension;

    private void LimitLogs()
    {
        var currentPath = this.GetCurrentPath();
        var directory = Path.GetDirectoryName(currentPath);
        var file = Path.GetFileName(currentPath);
        if (directory == null || file == null)
        {
            return;
        }

        long capacity = 0;
        SortedDictionary<string, long> pathToSize = new();
        try
        {
            foreach (var x in Directory.EnumerateFiles(directory, this.baseFile + "*" + this.baseExtension, SearchOption.TopDirectoryOnly))
            {
                if (x.Length == currentPath.Length)
                {
                    try
                    {
                        var size = new FileInfo(x).Length;
                        pathToSize.Add(x, size);
                        capacity += size;
                    }
                    catch
                    {
                    }
                }
            }
        }
        catch
        {
            return;
        }

        // this.logger?.GetWriter()?.Write($"Limit logs {capacity}/{this.maxCapacity} {directory}");
        foreach (var x in pathToSize)
        {
            if (capacity < this.maxCapacity)
            {
                break;
            }

            try
            {
                File.Delete(x.Key);
                this.logger?.GetWriter()?.Write($"Deleted: {x.Key}");
            }
            catch
            {
            }

            capacity -= x.Value;
        }
    }*/

    public int Count => this.queue.Count;

    private ILogger<IdFileLoggerWorker>? logger;
    private IdFileLoggerOptions options;
    private string basePath;
    private string baseFile;
    private string baseExtension;
    private SimpleLogFormatter formatter;

    private SemaphoreSlim semaphore = new(1, 1);
    private ConcurrentQueue<IdFileLoggerWork> queue = new();
    private Stream.GoshujinClass goshujin = new();
    // private DateTime limitLogTime;
    // private int limitLogCount = 0;
}

internal class IdFileLoggerWork
{
    public IdFileLoggerWork(LogEvent logEvent)
    {
        this.LogEvent = logEvent;
    }

    public LogEvent LogEvent { get; }
}
