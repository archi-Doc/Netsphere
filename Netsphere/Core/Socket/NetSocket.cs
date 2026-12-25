// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Net.Sockets;
using Netsphere.Packet;

namespace Netsphere.Core;

/// <summary>
/// Owns a UDP socket and its receive loop for one address family.
/// </summary>
public sealed class NetSocket
{
    private class RecvCore : ThreadCore
    {
        public static void Process(object? parameter)
        {
            var core = (RecvCore)parameter!;
            var socket = core.client;
            var remoteAddress = new SocketAddress(socket.AddressFamily);
            var remoteAddressSize = remoteAddress.Size;
            var socketAddressCache = new SocketAddressCache();
            var healthCheckMics = 0L;
            var healthCheckCount = 0;

            BytePool.RentedArray? rentArray = null;
            while (core.CanContinue)
            {
                try
                {// nspi 10^5
                    if (socket.Available == 0 && !socket.Poll(ReceiveTimeout * 1_000, SelectMode.SelectRead))
                    {// No packet has arrived. Unlike a receive timeout, this does not throw an exception.
                        continue;
                    }

                    rentArray ??= PacketPool.Rent();
                    remoteAddress.Size = remoteAddressSize;
                    var received = socket.ReceiveFrom(rentArray.Array, SocketFlags.None, remoteAddress);
                    // var vt = await udp.Client.ReceiveFromAsync(arrayOwner.ByteArray.AsMemory(), SocketFlags.None, remoteEP, core.CancellationToken);
                    if (NetConstants.LogLowLevelNet)
                    {
                        // core.socket.netTerminal.UnitLogger.Get<NetSocket>(LogLevel.Debug)?.Log($"Receive actual {received}");
                    }

                    if (received > NetConstants.MaxPacketLength)
                    {
                        continue;
                    }

                    var endpoint = socketAddressCache.GetEndPoint(remoteAddress);
                    if (received < PacketHeader.Length)
                    {
                        var currentMics = Mics.GetSystem();
                        if (currentMics - healthCheckMics >= HealthCheckIntervalMics)
                        {
                            healthCheckMics = currentMics;
                            healthCheckCount = 0;
                        }

                        var address = new NetAddress(endpoint.Address, (ushort)endpoint.Port);
                        if (healthCheckCount < MaxHealthChecksPerInterval && address.IsPrivateOrLocalLoopbackAddress())
                        {// Healthcheck. The limit ends an exchange with another node that also returns every short datagram.
                            healthCheckCount++;
                            socket.SendTo(rentArray.AsSpan(0, received), SocketFlags.None, remoteAddress);
                        }
                    }
                    else
                    {
                        try
                        {
                            core.socket.netTerminal.ProcessReceive(endpoint, rentArray, received);
                        }
                        catch
                        {// A handler failed, and the loop continues. Application code runs on this thread (the function for other packet types, the callback of a response channel), and its ObjectDisposedException must not be taken for the closed socket.
                        }
                    }
                }
                catch (ObjectDisposedException)
                {// The socket has been closed.
                    break;
                }
                catch
                {
                }
                finally
                {
                    if (rentArray is { ReferenceCount: > 1 })
                    {// Byte array is used by multiple owners. Return and rent a new one next time.
                        rentArray = rentArray.Return();
                    }
                }
            }

            rentArray?.Return();
        }

        public RecvCore(ExecutionGroup parent, NetSocket socket, UdpClient udp)
                : base(parent, Process, ExecutionCoreOptions.DelayedStart)
        {
            // this.Thread.Priority = ThreadPriority.AboveNormal;
            this.Thread.IsBackground = true;
            this.socket = socket;
            this.client = udp.Client; // Taken here, because Stop() can dispose the UdpClient before the thread runs, and its Client is null then.
        }

        private readonly NetSocket socket;
        private readonly Socket client;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="NetSocket"/> class. The library creates it.
    /// </summary>
    /// <param name="netTerminal">The terminal that processes the received packets.</param>
    public NetSocket(NetTerminal netTerminal)
    {
        this.netTerminal = netTerminal;
    }

    #region FieldAndProperty

#pragma warning disable SA1401 // Fields should be private
    internal volatile UdpClient? UnsafeUdpClient;
#pragma warning restore SA1401 // Fields should be private

    private const int ReceiveTimeout = 100;
    private const int MaxHealthChecksPerInterval = 100;
    private const long HealthCheckIntervalMics = 1_000_000; // 1s
    private const int SendBufferSize = 1 * 1024 * 1024;
    private const int ReceiveBufferSize = 4 * 1024 * 1024;

    private readonly NetTerminal netTerminal;
    private readonly Lock lifecycleLock = new();
    private RecvCore? recvCore;

    #endregion

    /// <summary>
    /// Starts a stopped socket with a new receive loop. Concurrent starts allow only one caller to succeed.
    /// </summary>
    /// <param name="parent">The execution group that owns the receive loop.</param>
    /// <param name="port">The UDP port, or zero to select an available port.</param>
    /// <param name="ipv6">Whether to use IPv6.</param>
    /// <param name="boundPort">The assigned port on success.</param>
    /// <returns>Whether binding and starting succeeded; false if already running or the parent is canceled.</returns>
    public bool Start(ExecutionGroup parent, int port, bool ipv6, out int boundPort)
    {
        using var scope = this.lifecycleLock.EnterScope();
        boundPort = 0;
        if (this.recvCore is not null || !parent.CanContinue)
        {
            return false;
        }

        try
        {
            this.PrepareUdpClient(port, ipv6);
            boundPort = ((IPEndPoint)this.UnsafeUdpClient!.Client.LocalEndPoint!).Port;
            this.recvCore = new RecvCore(parent, this, this.UnsafeUdpClient);
            this.recvCore.SendSignal(ExecutionSignal.Start);
        }
        catch
        {
            this.UnsafeUdpClient?.Dispose();
            this.UnsafeUdpClient = null;
            this.recvCore?.Dispose();
            this.recvCore = null;
            boundPort = 0;
            return false;
        }

        return true;
    }

    /// <summary>
    /// Closes the socket and releases its receive loop. Repeated calls are safe.
    /// </summary>
    public void Stop()
    {
        using var scope = this.lifecycleLock.EnterScope();
        var core = this.recvCore;
        this.recvCore = null;

        try
        {
            if (this.UnsafeUdpClient != null)
            {
                this.UnsafeUdpClient.Dispose();
                this.UnsafeUdpClient = null;
            }
        }
        catch
        {
        }

        core?.Dispose();
    }

    private void PrepareUdpClient(int port, bool ipv6)
    {
        var addressFamily = ipv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork;
        var udp = new UdpClient(addressFamily);
        try
        {
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);

            IPEndPoint endpoint;
            if (ipv6 &&
                !this.netTerminal.NetBase.NetOptions.EnableTemporaryIpv6Address &&
                OperatingSystem.IsWindows() &&
                NetHelper.TryGetStaticIpv6Address(out var ipv6Address))
            {
                endpoint = new IPEndPoint(ipv6Address, port);
            }
            else
            {
                endpoint = new IPEndPoint(ipv6 ? IPAddress.IPv6Any : IPAddress.Any, port);
            }

            udp.Client.Bind(endpoint);

            try
            {
                const int SIO_UDP_CONNRESET = -1744830452;
                udp.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
            }
            catch
            {
            }

            udp.Client.SendBufferSize = SendBufferSize;
            udp.Client.ReceiveBufferSize = ReceiveBufferSize;
            udp.Client.ReceiveTimeout = ReceiveTimeout;

            try
            {
                this.UnsafeUdpClient?.Dispose();
            }
            catch
            {
            }

            this.UnsafeUdpClient = udp;
        }
        catch
        {
            udp.Dispose();
            throw;
        }
    }
}
