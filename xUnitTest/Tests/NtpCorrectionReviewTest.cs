// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Arc.Threading;
using Arc.Unit;
using CrossChannel;
using Microsoft.Extensions.DependencyInjection;
using Netsphere;
using Netsphere.Misc;
using Tinyhand;
using Xunit;

namespace xUnitTest.NetsphereTest;

[Collection(NetFixtureCollection.Name)] // The corrected clock and the serializer's service provider are process-wide.
public class NtpCorrectionReviewTest : IDisposable
{
    private const string LocalHost = "127.0.0.1";
    private static readonly string FailingHost = new('x', 300); // Too long for a host name, so it fails without a DNS query.

    private readonly NetFixture fixture;

    public NtpCorrectionReviewTest(NetFixture fixture) => this.fixture = fixture;

    public void Dispose()
        => Time.SetNtpCorrection(default!);

    [Fact]
    public async Task NewInstanceMeasuresTheOffset()
    {// Hosts used to be added only on deserialization, so an instance created by the service provider always failed.
        using var server = new NtpServer(3600);
        var correction = Create(server.Port, LocalHost);
        var offset = await correction.SendAndReceiveOffset(TestContext.Current.CancellationToken);
        Assert.InRange(offset.TotalSeconds, 3595, 3605);
        Assert.True(await correction.CheckConnection(TestContext.Current.CancellationToken));
        Assert.Equal(2, server.Count);

        // Measuring alone does not change the clock.
        Assert.Equal((0L, 0), correction.GetTimeOffset());
        Assert.False(correction.TryGetCorrectedUtcNow(out var utcNow));
        Assert.InRange((DateTime.UtcNow - utcNow).TotalSeconds, -5, 5);
        Assert.False(correction.TryGetCorrectedMics(out var mics));
        Assert.InRange(Mics.GetFixedUtcNow() - mics, 0, Mics.FromSeconds(5));
        Assert.Null(Time.NtpCorrection);
    }

    [Fact]
    public async Task CorrectMicsAndUnitLoggerInstallsTheCorrection()
    {
        using var server = new NtpServer(0);
        var correction = Create(server.Port, FailingHost, LocalHost); // The first host fails.
        await correction.CorrectMicsAndUnitLogger(default, TestContext.Current.CancellationToken);
        var (offset, count) = correction.GetTimeOffset();
        Assert.Equal(1, count);
        Assert.InRange(offset, -5_000, 5_000);
        Assert.Same(correction, Time.NtpCorrection);
        Assert.True(correction.TryGetCorrectedUtcNow(out var utcNow));
        Assert.InRange((DateTime.UtcNow - utcNow).TotalSeconds, -10, 10);
        Assert.InRange((Time.GetCorrected() - utcNow).TotalSeconds, 0, 5);
        Assert.True(correction.TryGetCorrectedMics(out var mics));
        Assert.InRange(Mics.GetCorrected() - mics, 0, Mics.FromSeconds(5));

        // A failure keeps the previous correction.
        var other = Create(server.Port, FailingHost);
        await other.CorrectMicsAndUnitLogger(this.fixture.NetUnit.NetBase.LogService.GetLogger<NtpCorrection>(), TestContext.Current.CancellationToken);
        Assert.Equal((0L, 0), other.GetTimeOffset());
        Assert.Equal(TimeSpan.Zero, await other.SendAndReceiveOffset(TestContext.Current.CancellationToken));
        Assert.Same(correction, Time.NtpCorrection);
    }

    [Fact]
    public async Task CorrectAveragesTheHosts()
    {
        using var server = new NtpServer(0);
        var correction = Create(server.Port, LocalHost, "localhost");
        await correction.Correct(TestContext.Current.CancellationToken);
        Assert.Equal(2, correction.GetTimeOffset().TimeoffsetCount);
        Assert.InRange(correction.GetTimeOffset().MeanTimeoffset, -5_000, 5_000);
        Assert.Equal(2, server.Count);
        Assert.Same(correction, Time.NtpCorrection);

        // Every host was asked within the last hour.
        await correction.Correct(TestContext.Current.CancellationToken);
        Assert.Equal(2, server.Count);
        correction.AddHostnames();
        await correction.Correct(TestContext.Current.CancellationToken);
        Assert.Equal(4, server.Count);
    }

    [Fact]
    public async Task CorrectEndsWhenEveryHostFailsAndCanBeRepeated()
    {
        using var server = new NtpServer(0);
        var correction = Create(server.Port, FailingHost, FailingHost + "1", FailingHost + "2");
        await correction.Correct(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal((0L, 0), correction.GetTimeOffset());
        Assert.Null(Time.NtpCorrection);

        // Failed hosts are restored on the next call.
        correction.SetHostnamesForTest([FailingHost, LocalHost], server.Port);
        await correction.Correct(TestContext.Current.CancellationToken);
        Assert.Equal(1, correction.GetTimeOffset().TimeoffsetCount);
        Assert.Same(correction, Time.NtpCorrection);

        correction.SetHostnamesForTest([], server.Port);
        Assert.False(await correction.CheckConnection(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CancellationEndsTheExchange()
    {
        using var server = new NtpServer(0, respond: false);
        var correction = Create(server.Port, LocalHost);
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();
        await correction.Correct(canceled.Token);
        Assert.Equal((0L, 0), correction.GetTimeOffset());

        using var timeout = new CancellationTokenSource(50);
        var started = Stopwatch.GetTimestamp();
        await correction.Correct(timeout.Token); // The host stays in the list, because it did not fail.
        Assert.Equal(TimeSpan.Zero, await correction.SendAndReceiveOffset(timeout.Token));
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromMilliseconds(900));

        // Without a cancellation, the wait is limited to one second.
        Assert.False(await correction.CheckConnection(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task PersistedCorrectionIsInstalled()
    {
        TinyhandSerializer.ServiceProvider = new Provider();
        var correction = Create(1, LocalHost);
        var restored = TinyhandSerializer.DeserializeObject<NtpCorrection>(TinyhandSerializer.SerializeObject(correction))!;
        Assert.Equal((0L, 0), restored.GetTimeOffset());
        Assert.Null(Time.NtpCorrection); // There is nothing to install.

        using var server = new NtpServer(0);
        correction = Create(server.Port, LocalHost);
        await correction.Correct(TestContext.Current.CancellationToken);
        correction.LastCorrectedMics = 123;
        restored = TinyhandSerializer.DeserializeObject<NtpCorrection>(TinyhandSerializer.SerializeObject(correction))!;
        Assert.NotSame(correction, restored);
        Assert.Equal(correction.GetTimeOffset().TimeoffsetCount, restored.GetTimeOffset().TimeoffsetCount);
        Assert.InRange(restored.GetTimeOffset().MeanTimeoffset - correction.GetTimeOffset().MeanTimeoffset, -2, 2); // The offset is stored relative to the system clock and converted back, each in whole milliseconds.
        Assert.Equal(123, restored.LastCorrectedMics);
        Assert.Same(restored, Time.NtpCorrection);
    }

    [Theory]
    [InlineData(0x1c, 1, true)] // Server, synchronized.
    [InlineData(0x5c, 15, true)] // A leap second is announced.
    [InlineData(0x1c, 0, false)] // Kiss-o'-death.
    [InlineData(0x1c, 16, false)] // Unsynchronized.
    [InlineData(0xdc, 1, false)] // Unsynchronized (leap indicator 3).
    [InlineData(0x1b, 1, false)] // Not a server.
    public void OnlyUsableResponsesAreAccepted(byte header, byte stratum, bool expected)
    {
        var request = NtpPacket.CreateSendPacket();
        var response = NtpServer.CreateResponse(request.PacketData, 10);
        response[0] = header;
        response[1] = stratum;
        Assert.Equal(expected, new NtpPacket(response).IsResponseTo(request));

        response[31] ^= 1; // The response to another request.
        Assert.False(new NtpPacket(response).IsResponseTo(request));
        response[31] ^= 1;
        response.AsSpan(40).Clear(); // There is no transmit timestamp.
        Assert.False(new NtpPacket(response).IsResponseTo(request));
    }

    [Fact]
    public async Task ClockHandSurvivesAFailingListener()
    {
        var context = this.fixture.NetUnit.ServiceProvider.GetRequiredService<UnitContext>();
        var listener = new Listener();
        using var link = context.Radio.GetChannel<IClockHandTarget>().Open(listener, false);
        Assert.NotNull(link);
        using var clockHand = new ClockHand(context);
        clockHand.SendSignal(ExecutionSignal.Start);
        await listener.Completion.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.True(listener.Seconds >= 2);
    }

    private static NtpCorrection Create(int port, params string[] hostNames)
    {
        var correction = new NtpCorrection(default!);
        correction.SetHostnamesForTest(hostNames, port);
        return correction;
    }

    private sealed class Provider : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(NtpCorrection) ? Create(1, LocalHost) : default;
    }

    private sealed class Listener : IClockHandTarget
    {
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Seconds { get; private set; }

        void IClockHandTarget.OnEverySecond()
        {
            if (++this.Seconds == 1)
            {
                throw new InvalidOperationException("The first tick fails.");
            }

            this.Completion.TrySetResult();
        }

        void IClockHandTarget.OnEveryMinute()
        {
        }
    }

    private sealed class NtpServer : IDisposable
    {// A local time server whose clock differs by the specified number of seconds.
        private readonly UdpClient udp = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly CancellationTokenSource cancellation = new();
        private readonly int offsetSeconds;
        private readonly bool respond;
        private int count;

        public NtpServer(int offsetSeconds, bool respond = true)
        {
            this.offsetSeconds = offsetSeconds;
            this.respond = respond;
            _ = this.Process();
        }

        public int Port => ((IPEndPoint)this.udp.Client.LocalEndPoint!).Port;

        public int Count => Volatile.Read(ref this.count);

        public static byte[] CreateResponse(ReadOnlySpan<byte> request, int offsetSeconds)
        {
            var response = new byte[48];
            response[0] = 0x1c; // Version 3, server.
            response[1] = 1;
            var transmitted = BinaryPrimitives.ReadUInt64BigEndian(request.Slice(40));
            BinaryPrimitives.WriteUInt64BigEndian(response.AsSpan(24), transmitted);
            BinaryPrimitives.WriteUInt64BigEndian(response.AsSpan(32), transmitted + ((ulong)offsetSeconds << 32));
            BinaryPrimitives.WriteUInt64BigEndian(response.AsSpan(40), transmitted + ((ulong)offsetSeconds << 32));
            return response;
        }

        public void Dispose()
        {
            this.cancellation.Cancel();
            this.udp.Dispose();
            this.cancellation.Dispose();
        }

        private async Task Process()
        {
            var cancellationToken = this.cancellation.Token;
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    var request = await this.udp.ReceiveAsync(cancellationToken);
                    Interlocked.Increment(ref this.count);
                    if (this.respond)
                    {
                        await this.udp.SendAsync(CreateResponse(request.Buffer, this.offsetSeconds), request.RemoteEndPoint, cancellationToken);
                    }
                }
                catch (SocketException)
                {// A client has already closed its socket.
                }
                catch
                {
                    return;
                }
            }
        }
    }
}
