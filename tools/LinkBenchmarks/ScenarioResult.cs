// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Globalization;

namespace Netsphere.LinkBenchmarks;

/// <summary>
/// The result of one run of a scenario.
/// </summary>
/// <param name="Name">The name of the scenario.</param>
/// <param name="Succeeded">Whether the workload was completed.</param>
/// <param name="Milliseconds">How long it took.</param>
/// <param name="BytesPerSecond">The number of bytes of both sides per second, without headers.</param>
/// <param name="Sent">The number of genes that both sides sent, each counted once.</param>
/// <param name="Resent">The number of genes that both sides sent again.</param>
/// <param name="Datagrams">The number of datagrams that both sides gave to the link.</param>
/// <param name="Lost">The number of datagrams that the link lost.</param>
/// <param name="Note">Further results, or the reason of a failure.</param>
internal sealed record ScenarioResult(string Name, bool Succeeded, long Milliseconds, long BytesPerSecond, long Sent, long Resent, long Datagrams, long Lost, string Note)
{
    private const string Header = "name,succeeded,milliseconds,bytesPerSecond,sent,resent,datagrams,lost,note";

    /// <summary>
    /// Writes the results to a file, one line for each run.
    /// </summary>
    /// <param name="path">The path of the file.</param>
    /// <param name="results">The results.</param>
    public static void Save(string path, IEnumerable<ScenarioResult> results)
    {
        if (Path.GetDirectoryName(Path.GetFullPath(path)) is { } directory)
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllLines(path, results.Select(x => string.Create(CultureInfo.InvariantCulture, $"{x.Name},{x.Succeeded},{x.Milliseconds},{x.BytesPerSecond},{x.Sent},{x.Resent},{x.Datagrams},{x.Lost},{x.Note.Replace(',', ';')}")).Prepend(Header));
    }

    /// <summary>
    /// Reads the results from a file that <see cref="Save"/> wrote.
    /// </summary>
    /// <param name="path">The path of the file.</param>
    /// <returns>The results.</returns>
    public static ScenarioResult[] Load(string path)
        => File.ReadLines(path).Skip(1).Select(static x =>
        {
            var y = x.Split(',', 9);
            return new ScenarioResult(y[0], bool.Parse(y[1]), Number(y[2]), Number(y[3]), Number(y[4]), Number(y[5]), Number(y[6]), Number(y[7]), y[8]);

            static long Number(string text)
                => long.Parse(text, CultureInfo.InvariantCulture);
        }).ToArray();
}
