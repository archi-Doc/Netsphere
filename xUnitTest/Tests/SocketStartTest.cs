// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Net;
using System.Net.Sockets;
using Arc.Threading;
using Microsoft.Extensions.DependencyInjection;
using Netsphere;
using Xunit;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// The start of a terminal whose UDP port belongs to another socket.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class SocketStartTest
{
    private readonly NetFixture fixture;

    public SocketStartTest(NetFixture fixture) => this.fixture = fixture;

    [Fact]
    public async Task TheStartWaitsUntilThePortIsFree()
    {
        using var other = Occupy(out var port);
        var product = new NetUnit.Builder().Build();
        try
        {
            var start = product.Run(new NetOptions { Port = port, }, true);
            await Task.Delay(100, TestContext.Current.CancellationToken); // The first attempt has failed at once. The next one follows half a second later.
            Assert.False(start.IsCompleted);
            other.Dispose();
            await start.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

            var unit = product.Context.ServiceProvider.GetRequiredService<NetUnit>();
            Assert.Equal(port, unit.NetTerminal.Port);
            Assert.True(unit.NetTerminal.IsActive);
            using var connection = await unit.NetTerminal.Connect(Alternative.NetNode);
            Assert.NotNull(connection);
        }
        finally
        {
            await product.Terminate();
        }
    }

    [Fact]
    public async Task TheStartFailsWhenThePortStaysInUse()
    {
        using var other = Occupy(out var port);
        var product = new NetUnit.Builder().Build();
        try
        {
            await Assert.ThrowsAsync<PanicException>(() => product.Run(new NetOptions { Port = port, }, true).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        }
        finally
        {
            await product.Terminate();
        }
    }

    [Fact]
    public async Task AStoppedStartDoesNotContinue()
    {
        using var other = Occupy(out var port);
        var product = new NetUnit.Builder().Build(); // It is only prepared: its sender is started by hand.
        var unit = product.Context.ServiceProvider.GetRequiredService<NetUnit>();
        unit.NetBase.SetOptions(new NetOptions { Port = port, });
        await product.Context.SendPrepareAsync(TestContext.Current.CancellationToken);
        Assert.Equal(port, unit.NetTerminal.Port);
        var sender = unit.NetTerminal.NetSender;
        try
        {
            var start = sender.StartAsync(unit.NetTerminal.ExecutionGroup);
            Assert.False(start.IsCompleted); // It waits for its second attempt.
            Assert.False(await sender.StartAsync(unit.NetTerminal.ExecutionGroup)); // A second start does not run beside the first one.
            sender.Stop();
            other.Dispose(); // The next attempt would succeed.
            Assert.False(await start.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            // The stopped start left nothing behind, so the port is free.
            using var socket = Bind(port);
            Assert.Equal(port, ((IPEndPoint)socket.LocalEndPoint!).Port);
        }
        finally
        {
            await product.Terminate();
        }
    }

    private static Socket Occupy(out ushort port)
    {
        while (true)
        {
            var socket = Bind(0);
            port = (ushort)((IPEndPoint)socket.LocalEndPoint!).Port;
            if (port is >= NetConstants.MinPort and <= NetConstants.MaxPort)
            {
                return socket;
            }

            socket.Dispose();
            port = (ushort)Random.Shared.Next(NetConstants.MinPort, NetConstants.MaxPort + 1);
            try
            {
                return Bind(port);
            }
            catch (SocketException)
            {// The port belongs to another process.
            }
        }
    }

    private static Socket Bind(ushort port)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            socket.ExclusiveAddressUse = true; // Otherwise Windows lets the socket of the library, which allows the reuse of its address, bind to the same port.
            socket.Bind(new IPEndPoint(IPAddress.Any, port));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
