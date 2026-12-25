// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using xUnitTest.NetsphereTest;

namespace Netsphere.LinkBenchmarks;

/// <summary>
/// A change of the link while the workload runs.
/// </summary>
/// <param name="After">The time after the start in milliseconds.</param>
/// <param name="Action">The change.</param>
internal sealed record LinkEvent(int After, Action<NetworkLink> Action);

/// <summary>
/// A workload over an emulated link.
/// </summary>
/// <param name="Name">The name. The letter is the group: see <see cref="All"/>.</param>
/// <param name="Link">The properties of the link.</param>
/// <param name="Workload">What the client does.</param>
/// <param name="Events">The changes of the link.</param>
/// <param name="Limit">The time in seconds after which the scenario counts as failed.</param>
/// <param name="MaxTransmissions">The number of requests that the agreement of the connection allows at the same time.</param>
internal sealed record Scenario(string Name, LinkSettings Link, Workload Workload, LinkEvent[]? Events = null, int Limit = 120, uint MaxTransmissions = 4)
{
    /// <summary>
    /// Gets all scenarios.
    /// </summary>
    public static Scenario[] All { get; } =
    [
        // A: random loss, RTT 20 ms.
        .. new[] { 0, 0.005, 0.01, 0.02, 0.05, 0.10, 0.20, }.Select(x => new Scenario($"A-echo1MB-loss{x * 100:0.#}", new(10, x), Workload.Echo(1_000_000))),
        new("A-echo300KB-loss30", new(10, 0.30), Workload.Echo(300_000)),
        new("A-echo100KB-loss50", new(10, 0.50), Workload.Echo(100_000)),

        // B: RTT 100 ms.
        .. new[] { 0, 0.01, 0.05, }.Select(x => new Scenario($"B-echo1MB-rtt100-loss{x * 100:0.#}", new(50, x), Workload.Echo(1_000_000))),

        // C: a limited rate. The queue of the link overflows when the sender is too fast.
        new("C-echo2MB-rate1MB", new(10, Rate: 1_000_000), Workload.Echo(2_000_000)),
        new("C-echo500KB-rate250KB", new(20, Rate: 250_000, Queue: 50), Workload.Echo(500_000)),
        new("C-echo4MB-rate4MB", new(5, Rate: 4_000_000, Queue: 50), Workload.Echo(4_000_000)),
        new("C-echo2MB-rate1MB-loss1", new(10, 0.01, Rate: 1_000_000), Workload.Echo(2_000_000)),
        new("C-echo2MB-rate1MB-q20", new(10, Rate: 1_000_000, Queue: 20), Workload.Echo(2_000_000)),
        new("C-echo1MB-rate500KB-q5", new(10, Rate: 500_000, Queue: 5), Workload.Echo(1_000_000)),
        new("C-echo2MB-rate1MB-loss5", new(10, 0.05, Rate: 1_000_000), Workload.Echo(2_000_000)),

        // D: the link is down for a while.
        new("D-echo2MB-rate1MB-down2s", new(10, Rate: 1_000_000), Workload.Echo(2_000_000), Interruption(500, 2_000)),
        new("D-echo1MB-down1s", new(10), Workload.Echo(1_000_000), Interruption(100, 1_000)),
        new("D-echo2MB-rate1MB-down3s", new(10, Rate: 1_000_000), Workload.Echo(2_000_000), Interruption(500, 3_000)),
        new("D-echo4MB-down300ms", new(10), Workload.Echo(4_000_000), Interruption(300, 300)),

        // E: many small requests.
        .. new[] { 0, 0.05, 0.10, 0.20, 0.30, 0.50, }.Select(x => new Scenario($"E-small200-loss{x * 100:0.#}", new(10, x), Workload.Requests(200))),
        new("E-small400x4-loss10", new(10, 0.10), Workload.Requests(400, concurrency: 4)),
        new("E-small400x4-loss30", new(10, 0.30), Workload.Requests(400, concurrency: 4)),
        new("E-small200-rtt100-loss20", new(50, 0.20), Workload.Requests(200)),

        // F: a stream from the server.
        .. new[] { 0, 0.02, 0.10, }.Select(x => new Scenario($"F-stream2MB-loss{x * 100:0.#}", new(10, x), Workload.Download(2_000_000))),

        // G: datagrams overtake each other, or arrive twice.
        new("G-echo1MB-jitter2", new(10, Jitter: 2), Workload.Echo(1_000_000)),
        new("G-echo1MB-jitter5", new(10, Jitter: 5), Workload.Echo(1_000_000)),
        new("G-echo1MB-jitter20", new(10, Jitter: 20), Workload.Echo(1_000_000)),
        new("G-echo1MB-dup5", new(10, Duplicate: 0.05), Workload.Echo(1_000_000)),
        new("G-echo1MB-jitter5-loss2", new(10, 0.02, Jitter: 5), Workload.Echo(1_000_000)),
        new("G-echo1MB-rtt100-jitter10", new(50, Jitter: 10), Workload.Echo(1_000_000)),
        new("G-small200-jitter5", new(10, Jitter: 5), Workload.Requests(200)),

        // H: bursts of losses, as by a fading radio link.
        new("H-echo1MB-burst20ms", new(10, 0.005, 20), Workload.Echo(1_000_000)),
        new("H-echo1MB-burst100ms", new(10, 0.002, 100), Workload.Echo(1_000_000)),
        new("H-echo1MB-burst500ms", new(10, 0.001, 500), Workload.Echo(1_000_000)),
        new("H-small200-burst50ms", new(10, 0.05, 50), Workload.Requests(200)),
        new("H-small200-burst300ms", new(10, 0.05, 300), Workload.Requests(200)),
        new("H-small200-burst1500ms", new(10, 0.03, 1_500), Workload.Requests(200)),

        // I: new connections, and connections that are closed and opened again for each request.
        new("I-connect30-loss10", new(10, 0.10), Workload.Connect(30)),
        new("I-connect30-loss30", new(10, 0.30), Workload.Connect(30)),
        new("I-connect30-loss50", new(10, 0.50), Workload.Connect(30)),
        new("I-reopen50-jitter2", new(10, Jitter: 2), Workload.Reopen(50)),
        new("I-reopen50-loss10", new(10, 0.10), Workload.Reopen(50)),

        // J: the round-trip time changes.
        new("J-echo2MB-rtt20to200", new(10), Workload.Echo(2_000_000), Delay(150, 100)),
        new("J-echo1MB-rate1MB-rtt20to200", new(10, Rate: 1_000_000), Workload.Echo(1_000_000), Delay(300, 100)),
        new("J-echo1MB-rtt20to120-loss5", new(10, 0.05), Workload.Echo(1_000_000), Delay(300, 60)),
        new("J-small200-rtt20to200", new(10), Workload.Requests(200), Delay(1_000, 100)),
        new("J-small200-rtt20to70", new(10), Workload.Requests(200), Delay(1_000, 35)),
        new("J-small100-rtt20to200-loss10", new(10, 0.10), Workload.Requests(100), Delay(500, 100)),
        new("J-echo2MB-rtt200to20", new(100), Workload.Echo(2_000_000), Delay(1_500, 10)),

        // K: requests of several datagrams: a burst of 3, a block of 6, and a block of about 45.
        new("K-mid200-clean", new(10), Workload.Requests(200, 3_000)),
        new("K-mid200-jitter2", new(10, Jitter: 2), Workload.Requests(200, 3_000)),
        new("K-mid200-jitter5", new(10, Jitter: 5), Workload.Requests(200, 3_000)),
        new("K-mid200-loss10", new(10, 0.10), Workload.Requests(200, 3_000)),
        new("K-block100-clean", new(10), Workload.Requests(100, 8_000)),
        new("K-block100-jitter5", new(10, Jitter: 5), Workload.Requests(100, 8_000)),
        new("K-block100-loss10", new(10, 0.10), Workload.Requests(100, 8_000)),
        new("K-block50-60KB-jitter5", new(10, Jitter: 5), Workload.Requests(50, 60_000)),
        new("K-block50-60KB-loss5", new(10, 0.05), Workload.Requests(50, 60_000)),

        // L: slow links, which have only a few datagrams in flight.
        new("L-echo100KB-rate50KB", new(10, Rate: 50_000), Workload.Echo(100_000)),
        new("L-echo100KB-rate50KB-q500", new(10, Rate: 50_000, Queue: 500), Workload.Echo(100_000)),
        new("L-echo100KB-rate25KB-rtt100", new(50, Rate: 25_000, Queue: 200), Workload.Echo(100_000)),
        new("L-echo200KB-rate100KB-rtt100", new(50, Rate: 100_000), Workload.Echo(200_000)),
        new("L-echo100KB-rate50KB-loss2", new(10, 0.02, Rate: 50_000), Workload.Echo(100_000)),
        new("L-echo300KB-rate125KB-q50", new(10, Rate: 125_000, Queue: 50), Workload.Echo(300_000)),

        // M: many requests at the same time, RTT 50 ms.
        .. new[] { 0, 0.01, 0.05, }.Select(x => new Scenario($"M-small3000x100-loss{x * 100:0.#}", new(25, x), Workload.Requests(3_000, concurrency: 100), MaxTransmissions: 100)),
        new("M-mid1000x100-loss1", new(25, 0.01), Workload.Requests(1_000, 3_000, 100), MaxTransmissions: 100),
    ];

    /// <summary>
    /// Determines whether the filter selects this scenario.
    /// </summary>
    /// <param name="filter">A part of the name, or the whole name followed by $.</param>
    /// <returns><see langword="true"/> if the scenario is selected.</returns>
    public bool Matches(string filter)
        => filter.EndsWith('$')
            ? this.Name.Equals(filter[..^1], StringComparison.OrdinalIgnoreCase)
            : this.Name.Contains(filter, StringComparison.OrdinalIgnoreCase);

    private static LinkEvent[] Interruption(int after, int duration)
        => [new(after, x => x.Interrupted = true), new(after + duration, x => x.Interrupted = false)];

    private static LinkEvent[] Delay(int after, int delay)
        => [new(after, x => x.DelayMilliseconds = delay)];
}
