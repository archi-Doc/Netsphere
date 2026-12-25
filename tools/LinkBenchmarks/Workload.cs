// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using Netsphere.Responder;

namespace Netsphere.LinkBenchmarks;

/// <summary>
/// What a workload did.
/// </summary>
/// <param name="Bytes">The number of bytes that both sides sent, without headers.</param>
/// <param name="Note">Further results.</param>
internal readonly record struct WorkloadResult(long Bytes, string Note = "");

/// <summary>
/// What the client does in a scenario. It throws <see cref="InvalidOperationException"/> if it fails.
/// </summary>
internal sealed class Workload
{
    private readonly Func<ClientConnection, Task<WorkloadResult>>? function;

    private Workload(Func<ClientConnection, Task<WorkloadResult>>? function, int numberOfConnections = 0)
    {
        this.function = function;
        this.NumberOfConnections = numberOfConnections;
    }

    /// <summary>
    /// Gets the number of connections to create one after another. 0: the workload uses one connection, which exists before the link gets its properties.
    /// </summary>
    public int NumberOfConnections { get; }

    /// <summary>
    /// Creates connections one after another over the impaired link.
    /// </summary>
    /// <param name="count">The number of connections.</param>
    /// <returns>The workload.</returns>
    public static Workload Connect(int count)
        => new(default, count);

    /// <summary>
    /// Sends one block, which the server sends back.
    /// </summary>
    /// <param name="length">The length of the block.</param>
    /// <returns>The workload.</returns>
    public static Workload Echo(int length)
        => new(async connection =>
        {
            var block = new byte[length];
            new Random(length).NextBytes(block);
            var response = await connection.SendAndReceive<Memory<byte>, Memory<byte>>(block);
            if (response.Result != NetResult.Success)
            {
                throw new InvalidOperationException(response.Result.ToString());
            }

            if (!block.AsSpan().SequenceEqual(response.Value.Span))
            {
                throw new InvalidOperationException("The block has changed.");
            }

            return new(length * 2L);
        });

    /// <summary>
    /// Sends requests, each of which starts after the response to the previous one.
    /// </summary>
    /// <param name="count">The number of requests.</param>
    /// <param name="length">The length of a request, and of its response.</param>
    /// <param name="concurrency">The number of requests at the same time.</param>
    /// <returns>The workload.</returns>
    public static Workload Requests(int count, int length = 64, int concurrency = 1)
        => new(async connection =>
        {
            var block = new byte[length];
            var latencies = new List<double>(count);
            var failures = new Dictionary<NetResult, int>();
            var number = 0;
            await Task.WhenAll(Enumerable.Range(0, concurrency).Select(_ => Task.Run(async () =>
            {
                while (Interlocked.Increment(ref number) <= count && connection.IsOpen)
                {
                    var started = Stopwatch.GetTimestamp();
                    var response = await connection.SendAndReceive<Memory<byte>, Memory<byte>>(block);
                    var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    lock (latencies)
                    {
                        latencies.Add(elapsed);
                        if (response.Result != NetResult.Success)
                        {
                            failures[response.Result] = failures.GetValueOrDefault(response.Result) + 1;
                        }
                    }
                }
            })));

            latencies.Sort();
            var note = $"latency p50 {Percentile(50):0} p90 {Percentile(90):0} p99 {Percentile(99):0} max {latencies[^1]:0}";
            if (failures.Count > 0 || latencies.Count < count)
            {
                throw new InvalidOperationException($"{string.Join(' ', failures.Select(x => $"{x.Key} x {x.Value}"))} after {latencies.Count} of {count} requests, {note}");
            }

            return new(2L * length * count, note);

            double Percentile(int percent)
                => latencies[Math.Min(latencies.Count - 1, latencies.Count * percent / 100)];
        });

    /// <summary>
    /// Closes the connection and opens it again for each request, like an application that connects for each group of operations.
    /// </summary>
    /// <param name="count">The number of requests.</param>
    /// <returns>The workload.</returns>
    public static Workload Reopen(int count)
        => new(async connection =>
        {
            var block = new byte[64];
            var failed = 0;
            for (var i = 0; i < count; i++)
            {
                connection.Dispose();
                await connection.NetTerminal.Connect(connection.DestinationNode, Connection.ConnectMode.ReuseOnly);
                var response = await connection.SendAndReceive<Memory<byte>, Memory<byte>>(block);
                failed += response.Result == NetResult.Success ? 0 : 1;
            }

            return failed == 0 ? new(2L * block.Length * count) : throw new InvalidOperationException($"{failed} of {count} requests failed");
        });

    /// <summary>
    /// Receives a stream from the server.
    /// </summary>
    /// <param name="length">The length of the stream.</param>
    /// <returns>The workload.</returns>
    public static Workload Download(int length)
        => new(async connection =>
        {
            var (result, stream) = await connection.SendAndReceiveStream(length, TestStreamResponder.Instance.DataId);
            if (result != NetResult.Success || stream is null)
            {
                throw new InvalidOperationException(result.ToString());
            }

            var buffer = new byte[100_000];
            var total = 0L;
            while (true)
            {
                var received = await stream.Receive(buffer);
                total += received.Written;
                if (received.Result == NetResult.Completed)
                {
                    break;
                }
                else if (received.Result != NetResult.Success)
                {
                    throw new InvalidOperationException($"{received.Result} after {total} bytes");
                }
            }

            return total == length ? new(total) : throw new InvalidOperationException($"{total} instead of {length} bytes");
        });

    /// <summary>
    /// Runs the workload.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <returns>What it did.</returns>
    public Task<WorkloadResult> Run(ClientConnection connection)
        => this.function!(connection);
}
