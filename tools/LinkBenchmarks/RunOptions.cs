// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using SimpleCommandLine;

namespace Netsphere.LinkBenchmarks;

/// <summary>
/// The options of <see cref="RunCommand"/>.
/// </summary>
internal sealed record RunOptions
{
    [SimpleOption(nameof(Filter), Description = "Part of the names of the scenarios to run, or a whole name followed by $")]
    public string Filter { get; init; } = string.Empty;

    [SimpleOption(nameof(List), Description = "Show the names of the scenarios without running them")]
    public bool List { get; init; }

    [SimpleOption(nameof(Repeat), Description = "Number of runs of each scenario")]
    public int Repeat { get; init; } = 1;

    [SimpleOption(nameof(Timeout), Description = "Transmission timeout in seconds")]
    public int Timeout { get; init; } = 4;

    [SimpleOption(nameof(Output), Description = "File to which the results are written (CSV)")]
    public string Output { get; init; } = string.Empty;

    [SimpleOption(nameof(Baseline), Description = "Result file of an earlier run to compare with")]
    public string Baseline { get; init; } = string.Empty;

    [SimpleOption(nameof(Trace), Description = "Directory to which the state of the connections is written every 2 milliseconds (CSV)")]
    public string Trace { get; init; } = string.Empty;
}
