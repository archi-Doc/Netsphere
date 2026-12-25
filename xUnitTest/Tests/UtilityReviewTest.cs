// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Arc;
using Arc.Collections;
using Arc.Crypto;
using Netsphere;
using Netsphere.Core;
using Netsphere.Crypto;
using Netsphere.Misc;
using Netsphere.Stats;
using Tinyhand;
using Xunit;

namespace xUnitTest.NetsphereTest;

public class UtilityReviewTest
{
    [Fact]
    public async Task SignalCompletesOneWait()
    {
        var signal = new StreamSignal();
        signal.Set();
        signal.Set(); // Signals without a waiter are combined.
        Assert.True(await signal.Wait(10_000));
        Assert.False(await signal.Wait(20));

        var wait = signal.Wait(10_000);
        Assert.False(wait.IsCompleted);
        signal.Set();
        Assert.True(await wait);
        Assert.False(await signal.Wait(1));

        wait = signal.Wait(Timeout.Infinite);
        signal.Close();
        Assert.True(await wait);
        Assert.True(await signal.Wait(Timeout.Infinite));
        signal.Set();
        signal.Close();
        Assert.True(await signal.Wait(Timeout.Infinite));
        Assert.True(await signal.Wait(Timeout.Infinite));
    }

    [Fact]
    public async Task SignalsAreNotLost()
    {
        const int Count = 20_000;

        var request = new StreamSignal();
        var response = new StreamSignal();
        var requested = 0;
        var responded = 0;
        var responder = Task.Run(
            async () =>
            {
                for (var i = 1; i <= Count; i++)
                {
                    while (Volatile.Read(ref requested) < i)
                    {
                        Assert.True(await request.Wait(30_000));
                    }

                    Volatile.Write(ref responded, i);
                    response.Set();
                }
            },
            TestContext.Current.CancellationToken);

        for (var i = 1; i <= Count; i++)
        {
            Volatile.Write(ref requested, i);
            request.Set();
            while (Volatile.Read(ref responded) < i)
            {
                Assert.True(await response.Wait(30_000));
            }
        }

        await responder;
    }

    [Fact]
    public void SocketAddressCacheReturnsTheAddressOfEveryPeer()
    {
        const int Count = 10_000; // More than the cache can hold.

        var cache = new SocketAddressCache();
        var received4 = new SocketAddress(AddressFamily.InterNetwork); // The socket reuses the received address.
        var received6 = new SocketAddress(AddressFamily.InterNetworkV6);
        for (var i = 0; i < Count * 2; i++)
        {
            var number = i % Count;
            var isIpv6 = (number & 1) != 0;
            var endPoint = new IPEndPoint(isIpv6 ? IPAddress.Parse($"2001:4860::{number:x}") : new([8, 8, (byte)(number >> 8), (byte)number]), 10_000 + number);
            var expected = endPoint.Serialize();
            Assert.Equal(expected, cache.GetSocketAddress(endPoint));
            Assert.Same(cache.GetSocketAddress(endPoint), cache.GetSocketAddress(new(endPoint.Address, endPoint.Port)));

            var received = isIpv6 ? received6 : received4;
            expected.Buffer.Span.Slice(0, expected.Size).CopyTo(received.Buffer.Span);
            var actual = cache.GetEndPoint(received);
            Assert.Equal(endPoint, actual);
            Assert.Same(actual, cache.GetEndPoint(expected));
        }
    }

    [Fact]
    public void WaitIntervalEndsWithTheTimeLimit()
    {
        var now = Stopwatch.GetTimestamp();
        Assert.Equal(NetConstants.WaitIntervalTimeSpan, NetHelper.GetWaitInterval(now, Timeout.InfiniteTimeSpan));
        Assert.Equal(NetConstants.WaitIntervalTimeSpan, NetHelper.GetWaitInterval(now, TimeSpan.FromHours(1)));
        Assert.Equal(TimeSpan.Zero, NetHelper.GetWaitInterval(now, TimeSpan.Zero));
        Assert.Equal(TimeSpan.Zero, NetHelper.GetWaitInterval(now - Stopwatch.Frequency, TimeSpan.FromSeconds(1)));

        var limit = NetConstants.WaitIntervalTimeSpan / 2;
        var interval = NetHelper.GetWaitInterval(Stopwatch.GetTimestamp(), limit);
        Assert.InRange(interval, TimeSpan.Zero, limit);
        Assert.Equal(0, interval.Ticks % TimeSpan.TicksPerMillisecond); // Timers ignore the fraction.
    }

    [Fact]
    public void ResultsAreReadFromTheDataOrTheIdentifier()
    {
        NetHelper.SerializeNetResult(NetResult.Timeout, out var rentMemory);
        NetHelper.DeserializeNetResult((ulong)NetResult.Closed, rentMemory.Span, out var result);
        Assert.Equal(NetResult.Timeout, result);
        Assert.True(NetHelper.TryDeserializeNetResult(rentMemory.Span, out result));
        Assert.Equal(NetResult.Timeout, result);
        rentMemory.Return();

        NetHelper.DeserializeNetResult((ulong)NetResult.Closed, default, out result);
        Assert.Equal(NetResult.Closed, result);
        Assert.False(NetHelper.TryDeserializeNetResult(default, out result));
        Assert.Equal(default, result);

        Assert.False(NetResult.Success.IsError());
        Assert.False(NetResult.Completed.IsError());
        Assert.True(NetResult.Timeout.IsError());
    }

    [Fact]
    public void SerializationHelpersReportFailures()
    {
        Assert.False(NetHelper.TrySerialize(this, out var rentMemory)); // No formatter
        Assert.True(rentMemory.IsEmpty);
        Assert.False(NetHelper.TrySerializeWithLength(this, out rentMemory));
        Assert.True(rentMemory.IsEmpty);

        var block = TestBlock.Create(1_000);
        Assert.True(NetHelper.TrySerialize(block, out rentMemory));
        Assert.True(NetHelper.Deserialize<TestBlock>(rentMemory, out var value));
        Assert.Equal(block, value);
        Assert.True(NetHelper.TryDeserialize(rentMemory.ReadOnly, out value));
        Assert.Equal(block, value);
        Assert.False(NetHelper.Deserialize<TestBlock>(rentMemory.Slice(0, 100), out value));
        Assert.Null(value);
        Assert.False(NetHelper.TryDeserialize(rentMemory.Slice(0, 100), out value));
        rentMemory.Return();

        Assert.True(NetHelper.TrySerializeWithLength(block, out rentMemory));
        Assert.Equal(rentMemory.Length - sizeof(int), BitConverter.ToInt32(rentMemory.Span));
        Assert.True(NetHelper.TryDeserialize(rentMemory.Slice(sizeof(int)), out value));
        Assert.Equal(block, value);
        rentMemory.Return();
    }

    [Fact]
    public void ObjectsHaveTextAndIdentifiers()
    {
        var address = new NetAddress(IPAddress.Parse("8.8.4.4"), 1_000);
        Assert.Equal(address, TinyhandSerializer.DeserializeObject<NetAddress>(FastBase64Url.Decode(address.ToBase64())));

        var block = TestBlock.Create(10);
        Assert.Equal(block.GetIdentifier(), TestBlock.Create(10).GetIdentifier());
        Assert.NotEqual(block.GetIdentifier(), TestBlock.Create(11).GetIdentifier());
        Assert.Equal(new Identifier(Blake3.Get256UInt64([0xc0])), default(TestBlock).GetIdentifier()); // Nil

        Assert.Equal("5678", 0x1234_5678ul.To4Hex());
        Assert.Equal("000a", 0x1_000au.To4Hex());

        var dataId = NetHelper.GetDataId<int, TestBlock>();
        Assert.Equal(TinyhandTypeIdentifier.GetTypeIdentifier<int>(), (uint)dataId);
        Assert.Equal(TinyhandTypeIdentifier.GetTypeIdentifier<TestBlock>(), (uint)(dataId >> 32));
    }

    [Fact]
    public void TestBlocksAreComparedByValue()
    {
        var block = TestBlock.Create(256);
        Assert.Equal(256, block.Data.Length);
        Assert.Equal(TestBlock.DataMax, TestBlock.Create(TestBlock.DataMax + 1).Data.Length);
        Assert.True(block.Equals(TestBlock.Create(256)));
        Assert.False(block.Equals(default));
        Assert.False(block.Equals(new() { N = block.N, Message = block.Message, Data = [1, 2, 3] }));
        Assert.Contains("Size:256", block.ToString());
    }

    [Fact]
    public void BenchTimerSummarizesTheIntervals()
    {
        var timer = new BenchTimer();
        Assert.Equal(string.Empty, timer.GetResult());
        Assert.Equal($"test: {0:F2} ms", timer.StopAndGetText("test")); // Not started
        Assert.Equal($"{0:F2} ms", timer.GetResult());

        timer.Restart();
        Thread.Sleep(15);
        timer.Stop();
        Assert.Matches(@"^\d+([.,]\d)? ms$", timer.GetResult());
        Thread.Sleep(110);
        Assert.Matches(@"^\d{3,} ms$", timer.StopAndGetText());
        Assert.Matches(@"^\d+([.,]\d)? ms \[2\] \(Min \d+([.,]\d)? ms, Max \d{3,} ms\)$", timer.GetResult());
        Assert.StartsWith("test: ", timer.GetResult("test"));

        timer.Clear();
        Assert.Equal(string.Empty, timer.GetResult("test"));
    }

    [Fact]
    public void TimeCorrectionIgnoresOutliers()
    {
        var tolerance = Mics.FromMinutes(1);
        CheckTime();
        for (var i = 0; i < TimeCorrection.MinCorrections; i++)
        {
            TimeCorrection.AddCorrection(Mics.GetFixedUtcNow());
        }

        CheckTime();
        for (var i = 0; i < TimeCorrection.MaxCorrections; i++)
        {
            var offset = (i & 3) switch
            {
                0 => Mics.FromHours(-1),
                1 => Mics.FromHours(1),
                _ => 0,
            };

            TimeCorrection.AddCorrection(Mics.GetFixedUtcNow() + offset);
        }

        CheckTime();

        void CheckTime()
        {
            TimeCorrection.GetCorrectedMics(out var mics);
            Assert.InRange(mics - Mics.GetFixedUtcNow(), -tolerance, tolerance);
            Assert.InRange(Mics.GetCorrected() - Mics.GetFixedUtcNow(), -tolerance, tolerance);
            Assert.InRange((Time.GetCorrected() - Time.GetFixedUtcNow()).TotalMinutes, -1, 1);
        }
    }

    [Fact]
    public void ClocksShareTheSameUnits()
    {
        Assert.InRange((Time.GetSystem() - Mics.GetSystem().MicsToDateTime()).TotalMinutes, -1, 1);
        Assert.InRange((Time.GetApplication() - Mics.GetApplication().MicsToDateTime()).TotalMinutes, -1, 1);
        Assert.InRange((Time.GetUtcNow() - Mics.GetUtcNow().MicsToDateTime()).TotalMinutes, -1, 1);
        Assert.InRange(Mics.GetApplication() - Mics.UpdateFastApplication(), -Mics.MicsPerMinute, 0);
        Assert.InRange(Mics.GetUtcNow() - Mics.UpdateFastUtcNow(), -Mics.MicsPerMinute, Mics.MicsPerMinute);
        Assert.InRange(Mics.GetFixedUtcNow() - Mics.UpdateFastFixedUtcNow(), -Mics.MicsPerMinute, 0);
        Assert.InRange(Mics.FastUtcNow - Mics.FastFixedUtcNow, -Mics.MicsPerMinute, Mics.MicsPerMinute);
        Assert.True(Mics.FastApplication <= Mics.GetApplication());

        var id = Mics.GetMicsId();
        Mics.UpdateFastCorrected();
        Assert.True(Mics.GetMicsId() > id);

        var last = 0L;
        Assert.True(MicsHelper.CheckInteval(ref last, 1));
        Assert.False(MicsHelper.CheckInteval(ref last, Mics.MicsPerDay));
        Assert.InRange(last, 1, Mics.GetSystem());

        Assert.Equal($"{1.5:0.00}d", Mics.FromDays(1.5).MicsToTimeSpanString());
        Assert.Equal($"{1.5:0.00}h", Mics.FromHours(1.5).MicsToTimeSpanString());
        Assert.Equal($"{1.5:0.00}m", Mics.FromMinutes(1.5).MicsToTimeSpanString());
        Assert.Equal($"{1.5:0.00}s", Mics.FromSeconds(1.5).MicsToTimeSpanString());
        Assert.Equal($"{1.5:0.00}ms", Mics.FromMilliseconds(1.5).MicsToTimeSpanString());
        Assert.Equal("2μs", Mics.FromNanoseconds(2_000).MicsToTimeSpanString());
        Assert.Equal("0001-01-02", Mics.MicsPerDay.MicsToDateTimeString("yyyy-MM-dd"));

        Assert.Equal(365 * 24 * 60 * 60, Seconds.FromYears(1));
        Assert.Equal(24 * 60 * 60, Seconds.FromDays(1));
        Assert.Equal(90 * 60, Seconds.FromHours(1.5));
        Assert.Equal(90, Seconds.FromMinutes(1.5));
    }

    [Fact]
    public void CubicRootIsCloseToTheExactRoot()
    {
        for (var value = 0ul; value < 1ul << 60; value += (value >> 5) + 1)
        {
            var exact = Math.Cbrt(value);
            Assert.InRange(CubicCongestionControl.CubicRoot(value), (exact * 0.99) - 1, (exact * 1.01) + 1);
        }
    }

    [Theory]
    [InlineData("1.2.3.4:5")]
    [InlineData("7&[::1]:1")]
    [InlineData("[::ffff:255.255.255.255]:65535")]
    [InlineData("12345&192.168.100.200:65535[2001:db8:1111:2222:3333:4444:5555:6666]:65535")]
    public void TextIsNotWrittenToAShortBuffer(string source)
    {
        Assert.True(NetAddress.TryParse(source, out var address));
        Check(address, source);

        var node = new NetNode(address, Alternative.PublicKey);
        Check(node, node.ToString());
        Assert.True(NetNode.TryParse(node.ToString(), out var parsed, out _));
        Assert.Equal(node, parsed);

        static void Check<T>(T value, string text)
            where T : IStringConvertible<T>
        {
            Assert.Equal(text.Length, value.GetStringLength());
            var buffer = new char[text.Length];
            for (var i = 0; i < text.Length; i++)
            {
                Assert.False(value.TryFormat(buffer.AsSpan(0, i), out var written));
                Assert.Equal(0, written);
            }

            Assert.True(value.TryFormat(buffer, out var length));
            Assert.Equal(text, new(buffer.AsSpan(0, length)));
        }
    }

    [Fact]
    public void AddressesAreComparedByFamily()
    {
        var ipv4 = IPAddress.Parse("8.8.4.4");
        var ipv6 = IPAddress.Parse("2001:4860:4860::8844");
        var address4 = new NetAddress(ipv4, 1_000);
        var address6 = new NetAddress(ipv6, 1_000);
        var dual = new NetAddress(ipv4, ipv6, 1_000);
        Assert.True(dual.IsValidIpv4AndIpv6);
        Assert.False(address4.IsValidIpv4AndIpv6);

        Assert.True(dual.EqualsIpv4OrIpv6(address4));
        Assert.True(dual.EqualsIpv4OrIpv6(address6));
        Assert.False(dual.EqualsIpv4OrIpv6(new(ipv4, 1_001)));
        Assert.False(address4.EqualsIpv4OrIpv6(address6));

        Assert.True(dual.Equals(new IPEndPoint(ipv4, 1_000)));
        Assert.True(dual.Equals(new IPEndPoint(ipv6, 1_000)));
        Assert.False(dual.Equals(new IPEndPoint(ipv6, 1_001)));
        Assert.False(dual.Equals(default(IPEndPoint)));
        Assert.False(address4.Equals(new IPEndPoint(ipv6, 1_000)));
        Assert.False(address6.Equals(new IPEndPoint(ipv4, 1_000)));

        Assert.Equal(new(ipv4, ipv6, 2_000), new NetAddress(dual, 2_000));
        Assert.Equal((ushort)3, new NetAddress(3, dual).RelayId);
        Assert.Equal(address4, new(new NetEndpoint(0, new(ipv4, 1_000))));
        Assert.Equal(address6, new(new NetEndpoint(0, new(ipv6, 1_000))));
        Assert.False(new NetAddress(default(NetEndpoint)).IsValid);
        Assert.False(new NetAddress(null, null, 1_000).IsValid);
        Assert.Throws<ArgumentException>(() => new NetAddress(ipv6, ipv6, 1_000));
        Assert.Throws<ArgumentException>(() => new NetAddress(ipv4, ipv4, 1_000));
        Assert.Equal(string.Empty, default(NetAddress).ToString());
        Assert.Equal(0, default(NetAddress).GetStringLength());

        var endpoint = new NetEndpoint(1, new(ipv4, 1_000));
        Assert.True(endpoint.Equals(new(1, new(ipv4, 1_000))));
        Assert.False(endpoint.Equals(new(2, endpoint.EndPoint)));
        Assert.True(endpoint.EndPointEquals(new(2, endpoint.EndPoint)));
        Assert.False(endpoint.EndPointEquals(default));
        Assert.True(default(NetEndpoint).EndPointEquals(default));
        Assert.False(new NetEndpoint(1, null).Equals(default));
        Assert.True(new NetEndpoint(1, null).Equals(new(1, null)));
        Assert.False(default(NetEndpoint).IsPrivateOrLocalLoopbackAddress());
    }

    [Fact]
    public void AddressParserChecksThePublicAddress()
    {
        Assert.True(NetAddress.TryParse(null, "ALTERNATIVE", out var address));
        Assert.Equal(Alternative.NetAddress, address);
        Assert.True(NetAddress.TryParse(null, "8.8.4.4:1000", out address));
        Assert.Equal(new(IPAddress.Parse("8.8.4.4"), 1_000), address);
        Assert.False(NetAddress.TryParse(null, "192.168.0.1:1000", out _)); // Private
        Assert.False(NetAddress.TryParse(null, "8.8.4.4", out _)); // No port

        Assert.True(NetAddress.Validate(IPAddress.Parse("8.8.4.4")));
        Assert.True(NetAddress.Validate(IPAddress.Parse("2001:4860:4860::8844")));
        Assert.False(NetAddress.Validate(IPAddress.Loopback));
        Assert.False(NetAddress.Validate(IPAddress.IPv6Loopback));

        Assert.True(IsPrivate("10.0.0.1:1"));
        Assert.True(IsPrivate("172.16.0.1:1"));
        Assert.True(IsPrivate("192.168.0.1:1"));
        Assert.True(IsPrivate("[fe80::1]:1"));
        Assert.True(IsPrivate("[fc00::1]:1"));
        Assert.False(IsPrivate("172.32.0.1:1"));
        Assert.False(IsPrivate("[2001:4860:4860::8844]:1"));

        static bool IsPrivate(string source)
        {
            Assert.True(NetAddress.TryParse(source, out var address));
            return address.IsPrivateOrLocalLoopbackAddress();
        }
    }

    [Fact]
    public void TheNameOfTheAlternativeAddressDoesNotDependOnTheCulture()
    {// The lower case of I is another letter in Turkish.
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
        try
        {
            Assert.True(NetAddress.TryParse(null, "ALTERNATIVE", out var address));
            Assert.Equal(Alternative.NetAddress, address);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public void NodeParserAcceptsTheAlternativeNode()
    {
        Assert.True(NetNode.TryParseNetNode(null, Alternative.ShortName, out var node));
        Assert.Same(Alternative.NetNode, node);
        Assert.True(NetNode.TryParseWithAlternative(Alternative.ShortName, out node, out var read));
        Assert.Same(Alternative.NetNode, node);
        Assert.Equal(Alternative.ShortName.Length, read);
        Assert.False(NetNode.TryParse(Alternative.ShortName, out _, out _));

        var source = $"8.8.4.4:1000{Alternative.PublicKey}";
        Assert.True(NetNode.TryParseNetNode(null, source, out node));
        Assert.Equal(source, node.ToString());
        Assert.True(node.IsValid);
        Assert.True(NetNode.TryParseWithAlternative(source + "abc", out node, out read));
        Assert.Equal(source.Length, read);
        Assert.False(NetNode.TryParseNetNode(null, "8.8.4.4:1000", out _));
        Assert.False(NetNode.TryParseNetNode(null, "8.8.4.4:1000(abc)", out _));
        Assert.False(NetNode.TryParseNetNode(null, Alternative.NetNode.ToString(), out _)); // The address is not public.

        var copy = new NetNode(node);
        Assert.True(copy.Equals((object)node));
        Assert.Equal(node.GetHashCode(), copy.GetHashCode());
        Assert.False(copy.Equals(null));
        Assert.True(copy.Validate());
        Assert.Equal(Alternative.NetNode, NetNode.Loopback(Alternative.Port, Alternative.PublicKey.ToString()));
        Assert.Equal(node, new NetNode(new NetEndpoint(0, new(IPAddress.Parse("8.8.4.4"), 1_000)), Alternative.PublicKey));
        Assert.False(new NetNode().IsValid);
    }
}
