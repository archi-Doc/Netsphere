// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Netsphere.Responder;
using SimpleCommandLine;
using xUnitTest.NetsphereTest;

namespace Netsphere.LinkBenchmarks;

/// <summary>
/// Runs the scenarios one after another, and shows how long they take.
/// </summary>
[SimpleCommand("run", IsDefault = true, Description = "Measure how long transfers take over emulated links with a delay, losses, a limited rate, or interruptions")]
internal sealed class RunCommand : ISimpleCommand<RunOptions>
{
    private readonly TextWriter console = Console.Out;
    private readonly List<ScenarioResult> results = [];
    private NetUnit netUnit = default!;
    private int seed;

    /// <inheritdoc/>
    public async Task Execute(RunOptions options, string[] args, CancellationToken cancellationToken)
    {
        var scenarios = Scenario.All.Where(x => x.Matches(options.Filter)).ToArray();
        if (options.List || scenarios.Length == 0)
        {
            foreach (var x in scenarios)
            {
                this.console.WriteLine($"{x.Name,-32} {x.Link}");
            }

            this.console.WriteLine($"{scenarios.Length} of {Scenario.All.Length} scenarios");
            return;
        }

        var baseline = options.Baseline.Length > 0 ? ScenarioResult.Load(options.Baseline) : [];
        if (!IsPortAvailable())
        {
            this.console.WriteLine($"UDP port {Alternative.Port} is in use. The tests and the other benchmarks use the same port, so run only one of them at a time.");
            Environment.ExitCode = 1;
            return;
        }

        if (options.Trace.Length > 0)
        {
            Directory.CreateDirectory(options.Trace);
        }

        Console.SetOut(TextWriter.Null); // The library logs to the console.
        var unit = new NetUnit.Builder().Build();
        await unit.Run(new NetOptions { EnableAlternative = true, EnableServer = true, EnablePing = true, NodeName = nameof(LinkBenchmarks), }, true);
        try
        {
            this.netUnit = unit.Context.ServiceProvider.GetRequiredService<NetUnit>();
            this.netUnit.NetBase.DefaultAgreement.MaxBlockSize = 16 * 1024 * 1024;
            this.netUnit.NetBase.DefaultAgreement.MaxStreamLength = 100 * 1024 * 1024;
            this.netUnit.NetBase.DefaultAgreement.TransmissionTimeout = TimeSpan.FromSeconds(options.Timeout);
            this.netUnit.Responders.Register(MemoryResponder.Instance);
            this.netUnit.Responders.Register(TestStreamResponder.Instance);

            this.console.WriteLine($"{"scenario",-32} {"ms",7} {"KB/s",7} {"sent",7} {"resent",7} {"lost",11}  link, note");
            for (var i = 0; i < options.Repeat; i++)
            {
                foreach (var x in scenarios)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var result = x.Workload.NumberOfConnections > 0 ? await this.Connect(x) : await this.Run(x, options.Trace);
                    this.results.Add(result);
                    this.console.WriteLine($"{result.Name,-32} {(result.Succeeded ? result.Milliseconds : "FAILED"),7} {result.BytesPerSecond / 1000,7} {result.Sent,7} {result.Resent,7} {$"{result.Lost}/{result.Datagrams}",11}  {x.Link}{(result.Note.Length > 0 ? ", " : string.Empty)}{result.Note}");
                }
            }
        }
        finally
        {
            await unit.Terminate();
            if (options.Output.Length > 0)
            {
                ScenarioResult.Save(options.Output, this.results);
            }
        }

        if (options.Repeat > 1 || baseline.Length > 0)
        {
            this.ShowSummary(baseline);
        }

        Environment.ExitCode = this.results.All(x => x.Succeeded) ? 0 : 1;
    }

    private static bool IsPortAvailable()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(IPAddress.Any, Alternative.Port));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private async Task<ScenarioResult> Run(Scenario scenario, string traceDirectory)
    {
        using var link = this.CreateLink(scenario);
        this.netUnit.NetBase.DefaultAgreement.MaxTransmissions = scenario.MaxTransmissions;
        using var connection = await this.netUnit.NetTerminal.Connect(link.GetNode(Alternative.NetNode.PublicKey), Connection.ConnectMode.NoReuse);
        if (connection is null ||
            ConnectionInspector.FindServerConnection(this.netUnit.Alternative!, connection.ConnectionId) is not { } server)
        {
            return new(scenario.Name, false, 0, 0, 0, 0, 0, 0, "No connection");
        }

        scenario.Link.Apply(link);
        using var traceCancellation = new CancellationTokenSource();
        var trace = traceDirectory.Length == 0
            ? Task.CompletedTask
            : ConnectionInspector.Trace(Path.Combine(traceDirectory, $"{scenario.Name}-{this.seed}.csv"), connection, server, link, traceCancellation.Token);

        var stopwatch = Stopwatch.StartNew();
        var workload = scenario.Workload.Run(connection);
        var succeeded = false;
        WorkloadResult result;
        try
        {
            foreach (var x in scenario.Events ?? [])
            {
                var wait = Math.Max(0, x.After - (int)stopwatch.ElapsedMilliseconds);
                await Task.WhenAny(workload, Task.Delay(wait));
                x.Action(link);
            }

            result = await workload.WaitAsync(TimeSpan.FromSeconds(scenario.Limit) - stopwatch.Elapsed);
            succeeded = true;
        }
        catch (Exception e) when (e is InvalidOperationException or TimeoutException or ArgumentOutOfRangeException)
        {// Failed, or not completed within the limit.
            result = new(0, e is InvalidOperationException ? e.Message : $"Not completed within {scenario.Limit} seconds");
        }

        var milliseconds = Math.Max(1, stopwatch.ElapsedMilliseconds);
        traceCancellation.Cancel();
        await trace;
        return new(
            scenario.Name,
            succeeded,
            milliseconds,
            result.Bytes * 1000 / milliseconds,
            connection.SendCount + server.SendCount,
            connection.ResendCount + server.ResendCount,
            link.ReceivedFromClient + link.ReceivedFromServer,
            link.LostFromClient + link.LostFromServer,
            result.Note);
    }

    private async Task<ScenarioResult> Connect(Scenario scenario)
    {
        using var link = this.CreateLink(scenario);
        scenario.Link.Apply(link);
        var count = scenario.Workload.NumberOfConnections;
        var latencies = new List<double>(count);
        var connected = 0;
        var stopwatch = Stopwatch.StartNew();
        for (var i = 0; i < count; i++)
        {
            var started = Stopwatch.GetTimestamp();
            using var connection = await this.netUnit.NetTerminal.Connect(link.GetNode(Alternative.NetNode.PublicKey), Connection.ConnectMode.NoReuse);
            latencies.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            if (connection is not null)
            {
                connected++;
            }
        }

        var milliseconds = stopwatch.ElapsedMilliseconds;
        latencies.Sort();
        return new(scenario.Name, connected == count, milliseconds, 0, 0, 0, link.ReceivedFromClient + link.ReceivedFromServer, link.LostFromClient + link.LostFromServer, $"connected {connected} of {count}, latency p50 {latencies[count / 2]:0} max {latencies[^1]:0}");
    }

    private NetworkLink CreateLink(Scenario scenario)
    {// Each run has its own seed, so repeated runs do not lose the same datagrams. The first run of a scenario always has the same one if the filter is the same.
        this.seed += 2; // One for each direction.
        return new(new IPEndPoint(IPAddress.Loopback, Alternative.Port), this.seed) { DelayMilliseconds = scenario.Link.Delay, };
    }

    private void ShowSummary(ScenarioResult[] baseline)
    {
        this.console.WriteLine();
        this.console.WriteLine($"{"mean of the successful runs",-32} {"ms",7} {"min",7} {"max",7} {"resent",7} {"failed",7} {"baseline ms",12} {"ratio",6}");
        foreach (var x in this.results.GroupBy(x => x.Name))
        {
            var succeeded = x.Where(x => x.Succeeded).ToArray();
            var earlier = baseline.Where(y => y.Name == x.Key && y.Succeeded).ToArray();
            if (succeeded.Length == 0)
            {
                this.console.WriteLine($"{x.Key,-32} {"-",7} {"-",7} {"-",7} {"-",7} {x.Count(),7}");
                continue;
            }

            var mean = succeeded.Average(x => x.Milliseconds);
            var comparison = earlier.Length == 0 ? string.Empty : $" {earlier.Average(x => x.Milliseconds),12:0} {mean / earlier.Average(x => x.Milliseconds),6:0.00}";
            this.console.WriteLine($"{x.Key,-32} {mean,7:0} {succeeded.Min(x => x.Milliseconds),7} {succeeded.Max(x => x.Milliseconds),7} {succeeded.Average(x => x.Resent),7:0} {x.Count() - succeeded.Length,7}{comparison}");
        }
    }
}
