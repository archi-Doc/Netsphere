// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Arc.Threading;
using Netsphere;
using Netsphere.Crypto;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// Forwards the datagrams between a client and a server like a network link: with a delay, a loss ratio, a limited rate, or an interruption.<br/>
/// The client connects to <see cref="Port"/> on the loopback address instead of the port of the server.
/// </summary>
internal sealed class NetworkLink : IDisposable
{
    private const int MaxDatagramLength = 2048;

    private readonly CancellationTokenSource cancellation = new();
    private readonly Socket front = CreateSocket(); // Faces the client.
    private readonly Socket back = CreateSocket(); // Faces the server.
    private readonly EndPoint server;
    private readonly Direction toServer;
    private readonly Direction toClient;
    private readonly Thread thread;
    private volatile EndPoint? client;
    private volatile int delayMilliseconds;
    private volatile int bytesPerSecond;
    private volatile int queueMilliseconds = 100;
    private volatile bool interrupted;
    private double lossRatio;

    public NetworkLink(EndPoint server, int seed = 1)
    {
        this.server = server;
        this.toServer = new(seed);
        this.toClient = new(seed + 1);
        _ = this.Receive(this.front, this.toServer, true);
        _ = this.Receive(this.back, this.toClient, false);
        this.thread = new(this.Deliver) { IsBackground = true, Priority = ThreadPriority.AboveNormal, };
        this.thread.Start();
    }

    /// <summary>
    /// Gets the port to which the client connects.
    /// </summary>
    public ushort Port
        => (ushort)((IPEndPoint)this.front.LocalEndPoint!).Port;

    /// <summary>
    /// Gets or sets the delay of each direction. The round-trip time is twice as long.
    /// </summary>
    public int DelayMilliseconds
    {
        get => this.delayMilliseconds;
        set => this.delayMilliseconds = value;
    }

    /// <summary>
    /// Gets or sets the ratio of the datagrams that are lost at random in each direction, from 0 to 1.
    /// </summary>
    public double LossRatio
    {
        get => Volatile.Read(ref this.lossRatio);
        set => Volatile.Write(ref this.lossRatio, value);
    }

    /// <summary>
    /// Gets or sets the rate of each direction in bytes per second. 0 means that the rate is not limited.
    /// </summary>
    public int BytesPerSecond
    {
        get => this.bytesPerSecond;
        set => this.bytesPerSecond = value;
    }

    /// <summary>
    /// Gets or sets how long a datagram may wait for a limited link. A datagram that would wait longer is dropped, as by a router whose queue is full.
    /// </summary>
    public int QueueMilliseconds
    {
        get => this.queueMilliseconds;
        set => this.queueMilliseconds = value;
    }

    /// <summary>
    /// Gets or sets a value indicating whether the link is down: every datagram is lost.
    /// </summary>
    public bool Interrupted
    {
        get => this.interrupted;
        set => this.interrupted = value;
    }

    /// <summary>
    /// Gets the number of datagrams that the client sent.
    /// </summary>
    public long ReceivedFromClient
        => Interlocked.Read(ref this.toServer.Received);

    /// <summary>
    /// Gets the number of datagrams of the client that were lost or dropped.
    /// </summary>
    public long LostFromClient
        => Interlocked.Read(ref this.toServer.Lost);

    /// <summary>
    /// Gets the number of datagrams that the server sent.
    /// </summary>
    public long ReceivedFromServer
        => Interlocked.Read(ref this.toClient.Received);

    /// <summary>
    /// Gets the number of datagrams of the server that were lost or dropped.
    /// </summary>
    public long LostFromServer
        => Interlocked.Read(ref this.toClient.Lost);

    /// <summary>
    /// Gets the node to which the client connects in order to reach the server through this link.
    /// </summary>
    /// <param name="publicKey">The public key of the server.</param>
    /// <returns>The node.</returns>
    public NetNode GetNode(EncryptionPublicKey publicKey)
        => new(new NetAddress(IPAddress.Loopback, this.Port), publicKey);

    public void Dispose()
    {
        this.cancellation.Cancel();
        this.front.Dispose();
        this.back.Dispose();
        this.thread.Join(TimeSpan.FromSeconds(1));
    }

    private static Socket CreateSocket()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        if (OperatingSystem.IsWindows())
        {// A datagram to a closed port must not fail the next receive (SIO_UDP_CONNRESET).
            socket.IOControl(unchecked((int)0x9800000C), [0], null);
        }

        socket.ReceiveBufferSize = 4 * 1024 * 1024;
        socket.SendBufferSize = 4 * 1024 * 1024;
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
    }

    private async Task Receive(Socket source, Direction direction, bool fromClient)
    {
        var buffer = new byte[MaxDatagramLength];
        var any = new IPEndPoint(IPAddress.Any, 0);
        while (!this.cancellation.IsCancellationRequested)
        {
            try
            {
                var r = await source.ReceiveFromAsync(buffer, SocketFlags.None, any, this.cancellation.Token).ConfigureAwait(false);
                if (fromClient)
                {
                    this.client = r.RemoteEndPoint;
                }

                Interlocked.Increment(ref direction.Received);
                var now = Stopwatch.GetTimestamp();
                long due;
                lock (direction)
                {
                    if (this.interrupted || (this.LossRatio is var ratio && ratio > 0 && direction.Random.NextDouble() < ratio))
                    {
                        Interlocked.Increment(ref direction.Lost);
                        continue;
                    }

                    due = now;
                    if (this.bytesPerSecond is var rate && rate > 0)
                    {// The datagram leaves after the previous ones.
                        var start = Math.Max(now, direction.BusyUntil);
                        if (start - now > this.queueMilliseconds * Stopwatch.Frequency / 1000)
                        {// The queue is full.
                            Interlocked.Increment(ref direction.Lost);
                            continue;
                        }

                        due = start + (r.ReceivedBytes * Stopwatch.Frequency / rate);
                        direction.BusyUntil = due;
                    }

                    due += this.delayMilliseconds * Stopwatch.Frequency / 1000;
                    direction.Queue.Enqueue((due, buffer.AsSpan(0, r.ReceivedBytes).ToArray()));
                }
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
            }
        }
    }

    private void Deliver()
    {
        using var microSleep = new MicroSleep();
        while (!this.cancellation.IsCancellationRequested)
        {
            this.Deliver(this.toServer, this.back, this.server);
            if (this.client is { } client)
            {
                this.Deliver(this.toClient, this.front, client);
            }

            microSleep.Sleep(250);
        }
    }

    private void Deliver(Direction direction, Socket socket, EndPoint destination)
    {
        var now = Stopwatch.GetTimestamp();
        while (true)
        {
            byte[] data;
            lock (direction)
            {// The delay may have been changed, so that the datagrams are not in order of their time. The order of the datagrams is kept.
                if (!direction.Queue.TryPeek(out var item) || item.Due > now)
                {
                    return;
                }

                data = direction.Queue.Dequeue().Data;
            }

            try
            {
                socket.SendTo(data, SocketFlags.None, destination);
            }
            catch (Exception e) when (e is ObjectDisposedException or SocketException)
            {
            }
        }
    }

    private sealed class Direction
    {
        public Direction(int seed)
        {
            this.Random = new(seed);
        }

#pragma warning disable SA1401 // Fields should be private
        public readonly Queue<(long Due, byte[] Data)> Queue = new();
        public readonly Random Random;
        public long BusyUntil;
        public long Received;
        public long Lost;
#pragma warning restore SA1401 // Fields should be private
    }
}
