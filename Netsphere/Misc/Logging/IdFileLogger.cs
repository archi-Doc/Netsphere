// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Logging;

/// <summary>
/// Buffers log events and writes them to files grouped by identifier.
/// </summary>
/// <typeparam name="TOption">The logger options type.</typeparam>
public class IdFileLogger<TOption> : BufferedLogOutput
    where TOption : IdFileLoggerOptions
{
    /// <summary>
    /// Initializes a new instance of the <see cref="IdFileLogger{TOption}"/> class. The service provider creates it.
    /// </summary>
    /// <param name="parent">The execution root of the application.</param>
    /// <param name="logUnit">The logging unit.</param>
    /// <param name="logService">The service that creates loggers.</param>
    /// <param name="options">The options.</param>
    public IdFileLogger(ExecutionRoot parent, LogUnit logUnit, ILogService logService, TOption options) // ExecutionRoot is registered in DI; ExecutionGroup is not.
        : base(logUnit)
    {
        if (string.IsNullOrEmpty(Path.GetDirectoryName(options.FilePath)))
        {
            options = options with
            {
                FilePath = Path.Combine(Directory.GetCurrentDirectory(), options.FilePath),
            };
        }

        this.worker = new(parent, logService, options);
        this.options = options;
        this.worker.SendSignal(ExecutionSignal.Start);
    }

    /// <summary>
    /// Queues an event. Events are dropped while the queue is full (<see cref="FileLogOutputOptions.MaxQueueLength"/>).
    /// </summary>
    /// <param name="logEvent">The event. Its event id selects the file.</param>
    public override void Output(LogEvent logEvent)
    {
        if (this.options.MaxQueueLength <= 0 || this.worker.Count < this.options.MaxQueueLength)
        {
            this.worker.Add(new(logEvent));
        }
    }

    /// <inheritdoc/>
    public override Task<int> FlushAsync(bool terminate) => this.worker.Flush(terminate);

    private IdFileLoggerWorker worker;
    private TOption options;
}
