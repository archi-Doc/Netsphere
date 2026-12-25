// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Arc.Collections;
using Arc.Unit;
using Microsoft.Extensions.DependencyInjection;
using Netsphere;
using Netsphere.Core;
using Netsphere.Packet;
using Xunit;

namespace xUnitTest.NetsphereTest;

[Collection(NetFixtureCollection.Name)]
public class RetransmissionReviewTest : IDisposable
{
    private readonly NetFixture fixture;
    private readonly ClientConnection connection;
    private readonly SendTransmission transmission;
    private readonly NetSender sender;

    public RetransmissionReviewTest(NetFixture fixture)
    {
        this.fixture = fixture;
        var terminal = this.fixture.NetUnit.NetTerminal;
        this.connection = new ClientConnection(terminal.PacketTerminal, terminal.ConnectionTerminal, 12345, Alternative.NetNode, new(0, new IPEndPoint(IPAddress.Loopback, 12345)));
        this.connection.Initialize(new ConnectionAgreement(), new byte[Connection.EmbryoSize]);
        this.transmission = new SendTransmission(this.connection, 42);
        var logger = this.fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>().RootLogService.GetLogger<NetSender>();
        this.sender = new(terminal, terminal.NetBase, logger);
        typeof(NetSender).GetMethod("Prepare", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(this.sender, null);
    }

    public void Dispose()
    {
        this.sender.Stop();
        this.transmission.Dispose();
        this.connection.Dispose();
    }

    [Fact]
    public void ParallelRequestsDoNotMultiplyTheRetransmissionInterval()
    {
        this.connection.AddRtt(200_000); // The timeout is longer than a pause of the test, which would send a gene twice in one round.
        ICongestionControl control = new NoCongestionControl();
        var genes = this.SendGenes(control, 5);
        for (var expected = 2; expected <= 16; expected *= 2)
        {
            Elapse(control, genes);
            control.Process(this.sender, 0, 0);
            Assert.Equal(expected, this.connection.Taichi);
            Assert.All(genes, x => Assert.Equal(expected, x.Taichi));
        }

        Assert.Equal(20, this.connection.ResendCount);

        // Another gene is acknowledged without having been resent: the path works, and the interval starts over.
        var next = this.SendGenes(control, 1)[0];
        Assert.Equal(16, next.Taichi);
        Assert.NotNull(next.Dispose(true));
        Assert.Equal(1, this.connection.Taichi);
        for (var expected = 1; expected <= 2; expected++)
        {
            Elapse(control, genes);
            control.Process(this.sender, 0, 0);
            Assert.Equal(expected, this.connection.Taichi);
            Assert.All(genes, x => Assert.Equal(expected, x.Taichi));
        }

        DisposeGenes(genes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyAGeneSentOnceEndsTheBackoff(bool cubic)
    {
        this.connection.AddRtt(1_000_000); // An acknowledgement counts as too early for 750 milliseconds after the gene was sent again, whatever time the test takes.
        ICongestionControl control = cubic ? new CubicCongestionControl(this.connection) : new NoCongestionControl();
        var genes = this.SendGenes(control, 3);
        Elapse(control, genes);
        for (var i = 0; i < genes.Length; i++)
        {// With this round-trip time, the window allows one gene each time.
            control.Process(this.sender, 0, 0);
        }

        Assert.Equal(3, this.connection.ResendCount);
        Assert.Equal(2, this.connection.Taichi);

        // The acknowledgement of a resent gene may belong to the first datagram. Neither the round-trip time nor the timeout can be derived from it.
        Assert.Null(genes[0].Dispose(true));
        Assert.Equal(2, this.connection.Taichi);
        Assert.Null(genes[1].Dispose(false));
        Assert.Equal(2, this.connection.Taichi);

        var next = this.SendGenes(control, 1)[0];
        Assert.NotNull(next.Dispose(true));
        Assert.Equal(1, this.connection.Taichi);
        DisposeGenes(genes);
    }

    [Fact]
    public void ARoundResendsEveryExpiredGene()
    {
        this.connection.AddRtt(100_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        var genes = this.SendGenes(control, 10);
        var interval = this.connection.RetransmissionTimeout;

        // The genes are older than the timeout, but not older than the interval to the next round.
        Elapse(control, genes, interval * 3 / 2);
        for (var i = 1; i <= genes.Length; i++)
        {// The window allows one gene each time.
            control.Process(this.sender, 0, 0);
            Assert.Equal(i, this.connection.ResendCount);
            Assert.Equal(2, this.connection.Taichi);
        }

        Assert.All(genes, x => Assert.Equal(SendGene.State.Resent, x.CurrentState));
        control.Process(this.sender, 0, 0);
        Assert.Equal(genes.Length, this.connection.ResendCount);

        // The next round waits twice as long.
        Elapse(control, genes, interval * 3 / 2);
        control.Process(this.sender, 0, 0);
        Assert.Equal(genes.Length, this.connection.ResendCount);
        Elapse(control, genes, interval);
        control.Process(this.sender, 0, 0);
        Assert.Equal(genes.Length + 1, this.connection.ResendCount);
        Assert.Equal(4, this.connection.Taichi);
        DisposeGenes(genes);
    }

    [Fact]
    public void AnInterruptionReducesTheWindowOnlyOnce()
    {
        this.connection.AddRtt(5_000);
        ICongestionControl control = new CubicCongestionControl(this.connection);
        var genes = this.SendGenes(control, 4);
        var initial = GetWindow();
        LoseEverything();
        var reduced = GetWindow();
        Assert.InRange(reduced, 1, initial * 0.9);

        // Nothing has been acknowledged since then.
        LoseEverything();
        Assert.Equal(reduced, GetWindow());

        Assert.Null(genes[0].Dispose(true));
        LoseEverything();
        Assert.InRange(GetWindow(), 1, reduced * 0.9);
        DisposeGenes(genes);

        void LoseEverything()
        {
            Elapse(control, genes);
            var resendCount = this.connection.ResendCount;
            control.Process(this.sender, 0, 0);
            Assert.True(this.connection.ResendCount > resendCount);
            control.Process(this.sender, 0, 0);
        }

        double GetWindow()
            => GetField<double>(control, "cwnd");
    }

    [Fact]
    public void TheRetransmissionIntervalIsLimited()
    {
        this.connection.AddRtt(5_000);
        var timeout = this.connection.RetransmissionTimeout;
        Assert.Equal(timeout, this.connection.GetTaichiTimeout(1));
        Assert.Equal(timeout * 2, this.connection.GetTaichiTimeout(2));
        Assert.Equal(1_000_000, this.connection.GetTaichiTimeout(int.MaxValue));

        for (var i = 0; i < 40; i++)
        {
            this.connection.DoubleTaichi();
        }

        Assert.Equal(1_000_000, this.connection.TaichiTimeout);
        for (var i = 0; i < 40; i++)
        {
            this.connection.AddRtt(1_000_000);
        }

        // A longer timeout is not cut.
        Assert.True(this.connection.RetransmissionTimeout > 1_000_000);
        Assert.Equal(this.connection.RetransmissionTimeout, this.connection.TaichiTimeout);
    }

    [Fact]
    public async Task TheTimeoutAdaptsToALongerRoundTripTime()
    {
        using var line = new DelayedLine(new IPEndPoint(IPAddress.Loopback, Alternative.NetNode.Address.Port));
        var node = new NetNode(new NetAddress(IPAddress.Loopback, line.Port), Alternative.NetNode.PublicKey);
        using var client = await this.fixture.NetUnit.NetTerminal.Connect(node, Connection.ConnectMode.NoReuse);
        Assert.NotNull(client);
        var service = client.GetService<IBasicService>();
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(i + 1, await service.IncrementInt(i));
        }

        Assert.InRange(client.SmoothedRtt, 0, 50_000);

        // Every datagram is resent before its acknowledgement can arrive, until the interval exceeds the new round-trip time.
        line.DelayMilliseconds = 100;
        for (var i = 0; i < 40 && (client.SmoothedRtt < 60_000 || client.RetransmissionTimeout <= 200_000); i++)
        {
            Assert.Equal(i + 1, await service.IncrementInt(i).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        }

        // The estimate follows the samples step by step. On a loaded machine it starts higher and varies less, so the timeout can need a request more than the estimate.
        Assert.InRange(client.SmoothedRtt, 60_000, 1_000_000);
        Assert.True(client.RetransmissionTimeout > 200_000);
    }

    private static void Elapse(ICongestionControl control, SendGene[] genes, int mics = 10_000_000)
    {// Moves everything that has happened into the past.
        foreach (var x in genes.Where(x => x.Node is not null))
        {
            Shift(x, "<SentMics>k__BackingField");
            if (x.Node is OrderedMultiMap<long, SendGene>.Node node)
            {
                GetField<OrderedMultiMap<long, SendGene>>(control, "genesInFlight").SetNodeKey(node, node.Key - mics);
            }
        }

        if (control is CubicCongestionControl)
        {
            Shift(control, "refractoryMics");
            Shift(control, "brakeMics");
            Shift(control, "resendMics");
        }

        void Shift(object instance, string name)
            => instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, GetField<long>(instance, name) - mics);
    }

    private static T GetField<T>(object instance, string name)
        => (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

    private static void DisposeGenes(SendGene[] genes)
    {
        foreach (var x in genes)
        {
            x.Dispose(false);
        }
    }

    private SendGene[] SendGenes(ICongestionControl control, int count)
    {
        this.connection.CongestionControl = control;
        var genes = new SendGene[count];
        for (var i = 0; i < count; i++)
        {
            genes[i] = new SendGene(this.transmission);
            genes[i].SetSend(PacketPool.Rent().AsMemory(0, PacketHeader.Length));
            Assert.True(genes[i].Send_NotThreadSafe(this.sender, 0));
        }

        return genes;
    }

    private sealed class DelayedLine : IDisposable
    {// Forwards the datagrams between a client and a server after a delay.
        private readonly CancellationTokenSource cancellation = new();
        private readonly Socket front = CreateSocket();
        private readonly Socket back = CreateSocket();
        private readonly EndPoint server;
        private volatile EndPoint? client;
        private volatile int delayMilliseconds;

        public DelayedLine(EndPoint server)
        {
            this.server = server;
            _ = this.Forward(this.front, true);
            _ = this.Forward(this.back, false);
        }

        public ushort Port
            => (ushort)((IPEndPoint)this.front.LocalEndPoint!).Port;

        public int DelayMilliseconds
        {
            get => this.delayMilliseconds;
            set => this.delayMilliseconds = value;
        }

        public void Dispose()
        {
            this.cancellation.Cancel();
            this.front.Dispose();
            this.back.Dispose();
        }

        private static Socket CreateSocket()
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            return socket;
        }

        private async Task Forward(Socket source, bool fromClient)
        {
            var buffer = new byte[2048];
            try
            {
                while (true)
                {
                    var r = await source.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), this.cancellation.Token);
                    if (fromClient)
                    {
                        this.client = r.RemoteEndPoint;
                    }

                    _ = this.Deliver(buffer.AsSpan(0, r.ReceivedBytes).ToArray(), fromClient);
                }
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }

        private async Task Deliver(byte[] data, bool fromClient)
        {
            try
            {
                if (this.delayMilliseconds > 0)
                {
                    await Task.Delay(this.delayMilliseconds, this.cancellation.Token);
                }

                await (fromClient ? this.back : this.front).SendToAsync(data, SocketFlags.None, fromClient ? this.server : this.client!, this.cancellation.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }
    }
}
