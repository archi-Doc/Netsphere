// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Netsphere.Core;
using xUnitTest.NetsphereTest;

namespace Netsphere.LinkBenchmarks;

/// <summary>
/// Reads the state of both sides of a connection.
/// </summary>
internal static class ConnectionInspector
{
    private const string Columns = "sent,resent,window,capacity,inFlight,lossQueue,backoff,smoothedRtt,retransmissionTimeout";

    /// <summary>
    /// Gets the server side of a connection.
    /// </summary>
    /// <param name="terminal">The terminal of the server.</param>
    /// <param name="connectionId">The connection id.</param>
    /// <returns>The connection, or <see langword="null"/> if it does not exist.</returns>
    public static ServerConnection? FindServerConnection(NetTerminal terminal, ulong connectionId)
    {
        var connections = ServerConnections(terminal.ConnectionTerminal);
        using (connections.LockObject.EnterScope())
        {
            return connections.ConnectionIdChain.TryGetValue(connectionId, out var connection) ? connection : null;
        }
    }

    /// <summary>
    /// Writes the state of both sides whenever it has changed, until the operation is canceled. The times are in milliseconds.
    /// </summary>
    /// <param name="path">The path of the file.</param>
    /// <param name="client">The client side.</param>
    /// <param name="server">The server side.</param>
    /// <param name="link">The link between them.</param>
    /// <param name="cancellationToken">The token that ends the operation.</param>
    /// <returns>The task.</returns>
    public static async Task Trace(string path, Connection client, Connection server, NetworkLink link, CancellationToken cancellationToken)
    {
        using var writer = new StreamWriter(path);
        writer.WriteLine($"time,{Prefix("client")},{Prefix("server")},link.fromClient,link.lostFromClient,link.fromServer,link.lostFromServer");
        var stopwatch = Stopwatch.StartNew();
        var previous = string.Empty;
        while (!cancellationToken.IsCancellationRequested)
        {
            var state = $"{Describe(client)},{Describe(server)},{link.ReceivedFromClient},{link.LostFromClient},{link.ReceivedFromServer},{link.LostFromServer}";
            if (state != previous)
            {
                previous = state;
                writer.WriteLine($"{stopwatch.ElapsedMilliseconds},{state}");
            }

            await Task.Delay(2, CancellationToken.None);
        }

        static string Prefix(string side)
            => string.Join(',', Columns.Split(',').Select(x => $"{side}.{x}"));
    }

    private static string Describe(Connection connection)
    {
        // A connection sends without a window until it has a transmission of more than three genes.
        var cubic = connection.CongestionControl as CubicCongestionControl;
        var window = cubic is null ? "," : string.Create(CultureInfo.InvariantCulture, $"{Window(cubic):0.##},{Capacity(cubic):0.##}");
        return string.Create(CultureInfo.InvariantCulture, $"{connection.SendCount},{connection.ResendCount},{window},{cubic?.NumberInFlight},{(cubic is null ? null : LossQueue(cubic).Count)},{connection.Taichi},{connection.SmoothedRtt / 1000d:0.#},{connection.RetransmissionTimeout / 1000d:0.#}");
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "serverConnections")]
    private static extern ref ServerConnection.GoshujinClass ServerConnections(ConnectionTerminal connectionTerminal);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "cwnd")]
    private static extern ref double Window(CubicCongestionControl congestionControl);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "capacity")]
    private static extern ref double Capacity(CubicCongestionControl congestionControl);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "genesLossDetected")]
    private static extern ref Queue<SendGene> LossQueue(CubicCongestionControl congestionControl);
}
