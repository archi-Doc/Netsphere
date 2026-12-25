// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Logging;

/// <summary>
/// Configures identifier-based log files and their retention.
/// </summary>
/// <remarks>
/// The event id is inserted before the extension of <see cref="FileLogOutputOptions.FilePath"/> as at least four hexadecimal digits in upper case: <c>Logs/Log.txt</c> becomes <c>Logs/Log002A.txt</c>.<br/>
/// Of the files of earlier sessions, only those with such a name are counted for <see cref="MaxStreamCapacity"/> and deleted by <see cref="FileLogOutputOptions.ClearLogsAtStartup"/>. A name of eight digits that is a date is left alone, because it is the daily file of <see cref="FileLogOutput{TOptions}"/>, which has the same default path.
/// </remarks>
public record class IdFileLoggerOptions : FileLogOutputOptions
{
    /// <summary>
    /// Initializes a new instance of the <see cref="IdFileLoggerOptions"/> class. The queue holds up to 10,000 events.
    /// </summary>
    public IdFileLoggerOptions()
    {
        this.FormatterOptions = new SimpleLogFormatterOptions(true) with
        {
            EventIdFormat = "X4",
        };

        this.MaxQueueLength = 10_000;
    }

    /// <summary>
    /// Gets the maximum number of log file streams kept open.
    /// </summary>
    public int MaxStreamCapacity { get; init; } = 10;
}
