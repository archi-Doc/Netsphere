// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Arc.Unit;
using Microsoft.Extensions.DependencyInjection;
using Netsphere;
using Netsphere.Crypto;
using Netsphere.Misc;
using Netsphere.Relay;
using Netsphere.Stats;
using Tinyhand;
using Tinyhand.IO;
using Xunit;

namespace xUnitTest.NetsphereTest;

[Collection(NetFixtureCollection.Name)] // The corrected clock and the serializer's service provider are process-wide.
public class NodeTimeAuditTest : IDisposable
{
    private const ushort Port = 50001;
    private const string LocalHost = "127.0.0.1";
    private static readonly IPAddress Ipv4 = IPAddress.Parse("8.8.4.4");
    private static readonly IPAddress Ipv6 = IPAddress.Parse("2001:4860:4860::8844");

    private readonly NetFixture fixture;

    public NodeTimeAuditTest(NetFixture fixture) => this.fixture = fixture;

    public void Dispose()
    {
        NtpCorrection.SetFixedClockDivergenceForTest(default);
        Time.SetNtpCorrection(default!);
        Mics.UpdateFastCorrected(); // The next test must not read a time cached with the correction of this test.
    }

    #region NetStats

    [Fact]
    public async Task MappedIpv4EndpointIsNotAnIpv6Observation()
    {// ::ffff:a.b.c.d passes the validation as its IPv4 part, and a single IPv6 observation switches the node to IPv6.
        var stats = this.CreateStats(await this.CreateNetBase(string.Empty, Port));
        var circuit = new RelayCircuit(this.fixture.NetUnit.NetTerminal, true);

        stats.ReportEndpoint(new IPEndPoint(Ipv4.MapToIPv6(), Port));
        Assert.False(stats.Ipv6Endpoint.TryGet(out _, out _));
        Assert.False(stats.Ipv4Endpoint.TryGet(out _, out _));
        stats.Update(circuit);
        Assert.False(stats.IsIpv6Supported);
        Assert.Null(stats.OwnNetNode);

        var dual = CreateNode(1).Address;
        Assert.True(stats.TryCreateEndpoint(ref dual, EndpointResolution.PreferIpv6, out var endpoint));
        Assert.Equal(AddressFamily.InterNetwork, endpoint.EndPoint?.AddressFamily);

        // An IPv6 address is still an observation.
        stats.ReportEndpoint(new IPEndPoint(Ipv6, Port));
        stats.Update(circuit);
        Assert.True(stats.IsIpv6Supported);
        Assert.True(stats.TryCreateEndpoint(ref dual, EndpointResolution.PreferIpv6, out endpoint));
        Assert.Equal(AddressFamily.InterNetworkV6, endpoint.EndPoint?.AddressFamily);
    }

    [Fact]
    public async Task EndpointOfAnotherFamilyIsIgnored()
    {// The endpoint was filed by the flag alone, and the own node cannot be built from an IPv6 address among the IPv4 endpoints.
        var stats = this.CreateStats(await this.CreateNetBase(string.Empty, Port));
        var circuit = new RelayCircuit(this.fixture.NetUnit.NetTerminal, true);

        stats.ReportEndpoint(false, new IPEndPoint(Ipv6, Port));
        stats.ReportEndpoint(true, new IPEndPoint(Ipv4, Port));
        stats.ReportEndpoint(true, new IPEndPoint(Ipv4.MapToIPv6(), Port));
        Assert.Equal(0, stats.Ipv4Endpoint.Count);
        Assert.Equal(0, stats.Ipv6Endpoint.Count);
        stats.Update(circuit); // This threw ArgumentException on every pass.
        Assert.False(stats.IsIpv6Supported);
        Assert.False(stats.TryGetOwnNetNode(out _));
        Assert.False(stats.GetOwnNetNode().Address.IsValid);

        // An endpoint of the queried family, and a failed query, are still recorded.
        stats.ReportEndpoint(false, new IPEndPoint(Ipv4, Port));
        stats.ReportEndpoint(true, null);
        Assert.True(stats.Ipv4Endpoint.TryGet(out var endpoint, out _));
        Assert.Equal(new IPEndPoint(Ipv4, Port), endpoint);
        Assert.Equal(1, stats.Ipv6Endpoint.Count);
        Assert.False(stats.Ipv6Endpoint.TryGet(out _, out _));
        stats.Update(circuit);
        Assert.Equal(new NetAddress(Ipv4, Port), stats.OwnNetNode?.Address);

        stats.ReportEndpoint(true, new IPEndPoint(Ipv6, Port));
        stats.ReportEndpoint(true, new IPEndPoint(Ipv6, Port));
        Assert.Equal(new NetAddress(Ipv4, Ipv6, Port), stats.GetOwnNetNode().Address);
    }

    [Fact]
    public async Task StoredEndpointOfAnotherFamilyIsNotRestored()
    {// Data stored before the family was checked can hold such an endpoint.
        var netBase = await this.CreateNetBase(string.Empty, Port);
        var stats = this.CreateStats(netBase);
        stats.Ipv4Endpoint.Add(new IPEndPoint(Ipv6, Port));
        stats.Ipv6Endpoint.Add(new IPEndPoint(Ipv4.MapToIPv6(), Port));

        var restored = this.Create<NetStats>(netBase, TinyhandSerializer.SerializeObject(stats));
        Assert.Equal(0, restored.Ipv4Endpoint.Count);
        Assert.Equal(0, restored.Ipv6Endpoint.Count);
        restored.Update(new RelayCircuit(this.fixture.NetUnit.NetTerminal, true));
        Assert.Null(restored.OwnNetNode);

        // Endpoints of the right family are restored as before.
        stats = this.CreateStats(netBase);
        stats.ReportEndpoint(new IPEndPoint(Ipv4, Port));
        stats.ReportEndpoint(new IPEndPoint(Ipv6, Port));
        restored = this.Create<NetStats>(netBase, TinyhandSerializer.SerializeObject(stats));
        Assert.Equal(new NetAddress(Ipv4, Ipv6, Port), restored.GetOwnNetNode().Address);
    }

    [Fact]
    public async Task ScatteredOutboundPortsAreASymmetricNat()
    {// The inconsistent state was only tested when there was no port at all, and then it is never inconsistent.
        var stats = this.CreateStats(await this.CreateNetBase(string.Empty, Port));
        var circuit = new RelayCircuit(this.fixture.NetUnit.NetTerminal, true);
        for (var i = 1; i <= 8; i++)
        {// Every node sees another port.
            stats.OutboundPort.Add(Port + i);
        }

        Assert.Equal(NodeType.Symmetric, stats.GetOwnNodeType());
        stats.Update(circuit);
        Assert.Equal(NodeType.Symmetric, stats.OwnNodeType);
        Assert.False(stats.IsOpenNode);

        for (var i = 0; i < 100 && !stats.OutboundPort.IsFixed; i++)
        {
            stats.OutboundPort.Add(Port + 1);
        }

        Assert.True(stats.OutboundPort.IsFixed);
        Assert.Equal(NodeType.Cone, stats.GetOwnNodeType());

        // A single differing report among the first observations leaves a majority, which is not a symmetric NAT.
        stats = this.CreateStats(await this.CreateNetBase(string.Empty, Port));
        foreach (var x in new[] { Port, Port, Port, Port + 1, })
        {
            stats.OutboundPort.Add(x);
            Assert.Equal(NodeType.Direct, stats.GetOwnNodeType());
        }

        Assert.True(stats.OutboundPort.IsInconsistent);
        stats.OutboundPort.Add(Port);
        Assert.True(stats.OutboundPort.IsFixed);
        Assert.Equal(NodeType.Direct, stats.GetOwnNodeType());
    }

    [Fact]
    public async Task PeerNodeIsClearedWhenTheRelayIsClosed()
    {// The address of the relay was kept after the incoming circuit was closed.
        var terminal = this.fixture.NetUnit.NetTerminal;
        var stats = this.CreateStats(await this.CreateNetBase(string.Empty, Port));
        using var connection = await terminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);

        var circuit = new RelayCircuit(terminal, true);
        stats.Update(circuit);
        Assert.Null(stats.PeerNetNode);

        Assert.Equal(RelayResult.Success, await circuit.AddRelay(circuit.NewAssignRelayBlock(), new(RelayResult.Success, 1, 2, 100, 1000, null), connection));
        stats.Update(circuit);
        var peer = stats.PeerNetNode;
        Assert.Equal((ushort)2, peer?.Address.RelayId);
        Assert.Equal(Alternative.Port, peer?.Address.Port);
        stats.Update(circuit);
        Assert.Same(peer, stats.PeerNetNode); // The node is not created again on every pass.

        await circuit.Close();
        stats.Update(circuit);
        Assert.Null(stats.PeerNetNode);
    }

    [Fact]
    public async Task PeerNodeIsClearedWhenTheNodeIsNoLongerOpen()
    {
        var stats = this.CreateStats(await this.CreateNetBase(string.Empty, Port));
        var circuit = new RelayCircuit(this.fixture.NetUnit.NetTerminal, true);
        for (var i = 0; i < 4; i++)
        {
            stats.ReportEndpoint(new IPEndPoint(Ipv4, Port));
            stats.OutboundPort.Add(Port);
        }

        stats.Update(circuit);
        Assert.True(stats.IsOpenNode);
        Assert.NotNull(stats.PeerNetNode);
        Assert.Same(stats.OwnNetNode, stats.PeerNetNode);

        stats.Reset(); // For example, the network has changed.
        stats.Update(circuit);
        Assert.False(stats.IsOpenNode);
        Assert.NotNull(stats.OwnNetNode); // The last known node is kept.
        Assert.Null(stats.PeerNetNode);
    }

    #endregion

    #region NodeControl

    [Fact]
    public void OneGossipMessageCannotReplaceTheActiveNodes()
    {// A node sends at most GetActiveNodesMax nodes, but every object of the message was processed, and the newest entries evict the others.
        var control = this.CreateNodeControl();
        var confirmed = Enumerable.Range(1, 3).Select(CreateNode).ToArray();
        foreach (var x in confirmed)
        {
            control.ReportActiveNodeConnection(x, ConnectionResult.Success);
        }

        var time = Mics.FastCorrected + Mics.FromSeconds(30);
        var message = Enumerable.Range(1000, NodeControl.MaxActiveNodes + 10).SelectMany(x => Serialize(CreateNode(x), time)).ToArray();
        control.ProcessGetActiveNodes(message);
        Assert.Equal(confirmed.Length + NodeControl.GetActiveNodesMax, control.CountActive);
        Assert.False(control.HasSufficientActiveNodes);
        foreach (var x in confirmed)
        {// Still known
            Assert.False(control.TryAddActiveNode(x));
        }

        // Objects that are not accepted count as well.
        time = Mics.FastCorrected + Mics.FromHours(1);
        message = Enumerable.Range(2000, NodeControl.GetActiveNodesMax).SelectMany(x => Serialize(CreateNode(x), time)).Concat(Serialize(CreateNode(3000), Mics.FastCorrected)).ToArray();
        control.ProcessGetActiveNodes(message);
        Assert.Equal(confirmed.Length + NodeControl.GetActiveNodesMax, control.CountActive);
    }

    [Fact]
    public void GossipedNodeWithoutAConnectionTimeIsIgnored()
    {// A negative time was stored, and it cannot be shown as a date.
        var control = this.CreateNodeControl();
        control.ProcessGetActiveNodes(Serialize(CreateNode(1), -1));
        control.ProcessGetActiveNodes(Serialize(CreateNode(2), 0));
        control.ProcessGetActiveNodes(Serialize(CreateNode(3), long.MinValue));
        Assert.Equal(0, control.CountActive);

        control.ProcessGetActiveNodes(Serialize(CreateNode(4), 1)); // Outdated, but valid. Trim() removes it.
        Assert.Equal(1, control.CountActive);
    }

    [Fact]
    public void OnlyConfirmedNodesBecomeLifelineNodes()
    {// A node known from gossip alone was stored as a lifeline node with a successful connection.
        var control = this.CreateNodeControl();
        control.ProcessGetActiveNodes(Serialize(CreateNode(1), Mics.FastCorrected - Mics.FromSeconds(1)));
        Assert.Equal(1, control.CountActive);
        control.MaintainLifelineNode(null);
        Assert.Equal(0, control.CountLinfelineOnline);
        Assert.Equal(0, control.CountLinfelineOffline);

        control.ReportActiveNodeConnection(CreateNode(1), ConnectionResult.Success);
        control.MaintainLifelineNode(null);
        Assert.Equal(1, control.CountLinfelineOnline);

        // Gossip that refreshes a confirmed node keeps it confirmed.
        control.ReportActiveNodeConnection(CreateNode(2), ConnectionResult.Success);
        control.ProcessGetActiveNodes(Serialize(CreateNode(2), Mics.FastCorrected + Mics.FromSeconds(1)));
        control.MaintainLifelineNode(null);
        Assert.Equal(2, control.CountLinfelineOnline);

        // Gossip that replaces the key does not: nothing is known about the node with the new key.
        control.ReportActiveNodeConnection(CreateNode(3), ConnectionResult.Success);
        control.ProcessGetActiveNodes(Serialize(new(CreateNode(3).Address, CreateKey(9)), Mics.FastCorrected + Mics.FromSeconds(1)));
        control.MaintainLifelineNode(null);
        Assert.Equal(2, control.CountLinfelineOnline);
        Assert.Equal(3, control.CountActive);

        // The node of an incoming connection is confirmed.
        Assert.True(control.TryAddActiveNode(CreateNode(4)));
        control.MaintainLifelineNode(null);
        Assert.Equal(3, control.CountLinfelineOnline);
    }

    [Fact]
    public void ConfirmedConnectionStoresTheConnectedKey()
    {// Gossip can replace the key of an address. The entry with the other key was marked as connected.
        var control = this.CreateNodeControl();
        var node = CreateNode(1);
        control.ProcessGetActiveNodes(Serialize(new(node.Address, CreateKey(2)), Mics.FastCorrected - Mics.FromSeconds(1)));
        control.ReportActiveNodeConnection(node, ConnectionResult.Success);
        Assert.Equal(node.PublicKey, GetSingle(control).PublicKey);
        control.MaintainLifelineNode(null);
        Assert.Equal(1, control.CountLinfelineOnline); // The connected node is confirmed.

        // The same for a lifeline node.
        var listed = CreateNode(3);
        control = this.Create<NodeControl>(listed.ToString());
        control.ProcessGetActiveNodes(Serialize(new(listed.Address, CreateKey(4)), Mics.FastCorrected - Mics.FromSeconds(1)));
        Assert.Equal(CreateKey(4), GetSingle(control).PublicKey);
        control.ReportLifelineNodeConnection(listed, ConnectionResult.Success);
        Assert.Equal(listed.PublicKey, GetSingle(control).PublicKey);
        Assert.Equal(1, control.CountLinfelineOnline);

        // With a full list, the entry is replaced as well.
        control = this.CreateNodeControl();
        var time = Mics.FastCorrected;
        for (var i = 0; i < NodeControl.MaxActiveNodes; i += NodeControl.GetActiveNodesMax)
        {
            control.ProcessGetActiveNodes(Enumerable.Range(i, NodeControl.GetActiveNodesMax).SelectMany(x => Serialize(new(CreateNode(1000 + x).Address, CreateKey(1)), time)).ToArray());
        }

        Assert.False(control.CanAddActiveNode);
        control.ReportActiveNodeConnection(CreateNode(1000), ConnectionResult.Success);
        Assert.Equal(NodeControl.MaxActiveNodes, control.CountActive);
        control.MaintainLifelineNode(null);
        Assert.True(control.TryGetLifelineOnlineNode(out var lifeline));
        Assert.True(CreateNode(1000).Equals(lifeline));

        static NetNode GetSingle(NodeControl control)
        {
            Assert.Equal(1, control.CountActive);
            Assert.True(control.TryGetActiveNode(out var node));
            return node;
        }
    }

    [Fact]
    public void GossipWithinTheClockSkewToleranceSurvivesTrim()
    {// A time up to a minute ahead is accepted, but Trim() removed every entry that was ahead of the clock.
        var control = this.CreateNodeControl();
        var node = CreateNode(1);
        control.ReportActiveNodeConnection(node, ConnectionResult.Success);
        control.ProcessGetActiveNodes(Serialize(node, Mics.FastCorrected + Mics.FromSeconds(10))); // Replaces the entry.
        control.Trim(false, true);
        Assert.Equal(1, control.CountActive);

        // An outdated entry is still removed.
        control.ProcessGetActiveNodes(Serialize(CreateNode(2), Mics.FastCorrected - NodeControl.OnlineValidMics - Mics.MicsPerSecond));
        Assert.Equal(2, control.CountActive);
        control.Trim(false, true);
        Assert.Equal(1, control.CountActive);
        Assert.False(control.TryAddActiveNode(node));
    }

    [Fact]
    public void LifelineNodesAreCopiedBesideOtherActiveNodes()
    {// Nothing was copied while there were at least as many active nodes as online lifeline nodes, whichever nodes they were.
        var nodes = Enumerable.Range(1, 2).Select(CreateNode).ToArray();
        var control = this.Create<NodeControl>(string.Join(',', nodes.AsEnumerable()));
        foreach (var x in nodes)
        {
            control.ReportLifelineNodeConnection(x, ConnectionResult.Success);
            control.ReportActiveNodeConnection(x, ConnectionResult.Failure);
        }

        Assert.Equal(2, control.CountLinfelineOnline);
        Assert.Equal(0, control.CountActive);
        control.ProcessGetActiveNodes(Serialize(CreateNode(3), Mics.FastCorrected - Mics.FromSeconds(1)));
        control.ProcessGetActiveNodes(Serialize(CreateNode(4), Mics.FastCorrected - Mics.FromSeconds(1)));
        Assert.Equal(2, control.CountActive);

        control.FromLifelineNodeToActiveNode();
        Assert.Equal(4, control.CountActive);
        control.FromLifelineNodeToActiveNode();
        Assert.Equal(4, control.CountActive);
        foreach (var x in nodes)
        {
            Assert.False(control.TryAddActiveNode(x));
        }
    }

    #endregion

    #region NtpCorrection

    [Fact]
    public async Task PersistedOffsetIsRelativeToTheSystemClock()
    {// The offset is measured against the fixed clock, which belongs to one process. It was stored and applied to the fixed clock of the next process as it was.
        TinyhandSerializer.ServiceProvider = new Provider(this, this.fixture.NetUnit.NetBase);
        using var server = new NtpServer();
        var correction = await CreateCorrected(server);
        var (offset, count) = correction.GetTimeOffset();

        // The fixed clock of the process that stores the offset is 40 milliseconds ahead of the system clock. The next process has just started.
        NtpCorrection.SetFixedClockDivergenceForTest(() => 40);
        var data = TinyhandSerializer.SerializeObject(correction);
        Assert.Equal((offset, count), correction.GetTimeOffset()); // Storing does not change the correction in use.
        Assert.Equal((offset + 40, count), ReadStored(data));
        NtpCorrection.SetFixedClockDivergenceForTest(() => 0);
        var restored = TinyhandSerializer.DeserializeObject<NtpCorrection>(data)!;
        Assert.Equal((offset + 40, count), restored.GetTimeOffset());
        Assert.Same(restored, Time.NtpCorrection);

        // The fixed clock of the process that loads the offset is 30 milliseconds behind.
        NtpCorrection.SetFixedClockDivergenceForTest(() => -30);
        restored = TinyhandSerializer.DeserializeObject<NtpCorrection>(data)!;
        Assert.Equal((offset + 70, count), restored.GetTimeOffset());

        // Without a divergence the stored value is the offset itself, which is what the previous version stored.
        NtpCorrection.SetFixedClockDivergenceForTest(() => 0);
        data = TinyhandSerializer.SerializeObject(correction);
        Assert.Equal((offset, count), ReadStored(data));
        restored = TinyhandSerializer.DeserializeObject<NtpCorrection>(data)!;
        Assert.Equal((offset, count), restored.GetTimeOffset());

        // The real divergence of this process is small, and it is the same when the offset is loaded again.
        NtpCorrection.SetFixedClockDivergenceForTest(default);
        restored = TinyhandSerializer.DeserializeObject<NtpCorrection>(TinyhandSerializer.SerializeObject(correction))!;
        Assert.InRange(restored.GetTimeOffset().MeanTimeoffset, offset - 100, offset + 100);
    }

    [Fact]
    public async Task TheLoggerOffsetIsRelativeToTheSystemClock()
    {// The logger adds the offset to the system clock, but the offset is measured against the fixed clock.
        using var server = new NtpServer();
        var correction = CreateCorrection(server.Port, LocalHost);
        NtpCorrection.SetFixedClockDivergenceForTest(() => 3_600_000); // The system clock was set back by an hour.
        try
        {
            for (var i = 0; i < 10 && correction.GetTimeOffset().TimeoffsetCount == 0; i++)
            {
                await correction.CorrectMicsAndUnitLogger(default, TestContext.Current.CancellationToken);
            }

            Assert.Equal(1, correction.GetTimeOffset().TimeoffsetCount);
            var logEvent = new LogEvent(default!, typeof(NodeTimeAuditTest), LogLevel.Information, 0, string.Empty);
            Assert.InRange((logEvent.Timestamp - DateTimeOffset.UtcNow).TotalMinutes, 59, 61);
            Assert.InRange(correction.GetTimeOffset().MeanTimeoffset, -10_000, 10_000); // The corrected clocks use the fixed clock.
        }
        finally
        {
            LogUnit.SetTimestampOffset(TimeSpan.Zero);
        }
    }

    [Fact]
    public void StateWithoutAMeasurementIsStoredWithoutAnOffset()
    {
        TinyhandSerializer.ServiceProvider = new Provider(this, this.fixture.NetUnit.NetBase);
        var correction = CreateCorrection(1, LocalHost);
        NtpCorrection.SetFixedClockDivergenceForTest(() => 40);
        var data = TinyhandSerializer.SerializeObject(correction);
        Assert.Equal((0L, 0), ReadStored(data));

        NtpCorrection.SetFixedClockDivergenceForTest(() => -30);
        var restored = TinyhandSerializer.DeserializeObject<NtpCorrection>(data)!;
        Assert.Equal((0L, 0), restored.GetTimeOffset());
        Assert.Null(Time.NtpCorrection);
    }

    [Fact]
    public async Task FailedAttemptDoesNotPostponeTheNextCorrection()
    {// The time of the attempt is set before the servers are asked. A stored failure made the next process wait for the rest of the hour.
        TinyhandSerializer.ServiceProvider = new Provider(this, this.fixture.NetUnit.NetBase);
        var now = Mics.GetUtcNow();
        var correction = CreateCorrection(1, LocalHost);
        correction.LastCorrectedMics = now - Mics.FromMinutes(1);
        Assert.False(correction.TryGetTimeUntilNextCorrection(now, out var remaining));
        Assert.Equal(0, remaining);

        var restored = TinyhandSerializer.DeserializeObject<NtpCorrection>(TinyhandSerializer.SerializeObject(correction))!;
        Assert.Equal(correction.LastCorrectedMics, restored.LastCorrectedMics);
        Assert.False(restored.TryGetTimeUntilNextCorrection(now, out _));

        // After a measurement, the correction is kept for the rest of the hour.
        using var server = new NtpServer();
        correction = await CreateCorrected(server);
        correction.LastCorrectedMics = now - Mics.FromMinutes(1);
        Assert.True(correction.TryGetTimeUntilNextCorrection(now, out remaining));
        Assert.Equal(Mics.FromMinutes(59), remaining);
        restored = TinyhandSerializer.DeserializeObject<NtpCorrection>(TinyhandSerializer.SerializeObject(correction))!;
        Assert.True(restored.TryGetTimeUntilNextCorrection(now, out remaining));
        Assert.Equal(Mics.FromMinutes(59), remaining);

        correction.LastCorrectedMics = now - Mics.FromHours(2);
        Assert.False(correction.TryGetTimeUntilNextCorrection(now, out _));
        correction.LastCorrectedMics = now - Mics.FromHours(1);
        Assert.False(correction.TryGetTimeUntilNextCorrection(now, out _));
        correction.LastCorrectedMics = now;
        Assert.False(correction.TryGetTimeUntilNextCorrection(now, out _));
        correction.LastCorrectedMics = now + Mics.FromMinutes(1); // The clock was set back.
        Assert.False(correction.TryGetTimeUntilNextCorrection(now, out remaining));
        Assert.Equal(0, remaining);
    }

    #endregion

    private static NetNode CreateNode(int number)
        => new(new NetAddress(new IPAddress([8, 1, (byte)(number >> 8), (byte)number]), IPAddress.Parse($"2001:4860::{number:x}"), Port), CreateKey(number));

    private static EncryptionPublicKey CreateKey(int number)
        => new((ulong)number, 1, 2, 3);

    private static byte[] Serialize(NetNode node, long lastConnectedMics)
        => TinyhandSerializer.SerializeObject(new ActiveNode(new LifelineNode(node) { LastConnectedMics = lastConnectedMics }));

    private static NtpCorrection CreateCorrection(int port, params string[] hostNames)
    {
        var correction = new NtpCorrection(default!);
        correction.SetHostnamesForTest(hostNames, port);
        return correction;
    }

    private static async Task<NtpCorrection> CreateCorrected(NtpServer server)
    {
        var correction = CreateCorrection(server.Port, LocalHost);
        for (var i = 0; i < 10 && correction.GetTimeOffset().TimeoffsetCount == 0; i++)
        {// The host is asked again if the answer did not arrive within a second.
            await correction.Correct(TestContext.Current.CancellationToken);
        }

        Assert.Equal(1, correction.GetTimeOffset().TimeoffsetCount);
        Assert.InRange(correction.GetTimeOffset().MeanTimeoffset, -5_000, 5_000);
        return correction;
    }

    private static (long MeanTimeoffset, int TimeoffsetCount) ReadStored(byte[] data)
    {// The layout of the stored object: the time of the last correction, the hosts, the number of measurements, and the offset in milliseconds.
        var reader = new TinyhandReader(data);
        Assert.Equal(4, reader.ReadArrayHeader());
        reader.Skip();
        reader.Skip();
        var count = reader.ReadInt32();
        return (reader.ReadInt64(), count);
    }

    private async Task<NetBase> CreateNetBase(string nodeList, int port)
    {
        var context = this.fixture.NetUnit.ServiceProvider.GetRequiredService<UnitContext>();
        var logUnit = this.fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>();
        var netBase = new NetBase(context, logUnit, logUnit.RootLogService);
        netBase.SetOptions(new() { NodeList = nodeList, Port = port });
        await netBase.PrepareAsync(context, TestContext.Current.CancellationToken);
        return netBase;
    }

    private NodeControl CreateNodeControl()
        => new(this.fixture.NetUnit.NetBase);

    private NetStats CreateStats(NetBase netBase)
        => new(this.fixture.NetUnit.ServiceProvider.GetRequiredService<ILogger<NetStats>>(), netBase, new(netBase));

    private T Create<T>(string nodeList = "", byte[]? data = null)
        where T : class, ITinyhandSerializable<T>, ITinyhandReconstructable<T>
        => this.Create<T>(this.CreateNetBase(nodeList, Port).Result, data);

    private T Create<T>(NetBase netBase, byte[]? data)
        where T : class, ITinyhandSerializable<T>, ITinyhandReconstructable<T>
    {// Creates the object with the serializer, which obtains the instance from the service provider.
        TinyhandSerializer.ServiceProvider = new Provider(this, netBase);
        if (data is not null)
        {
            return TinyhandSerializer.DeserializeObject<T>(data)!;
        }

        T? value = default;
        TinyhandSerializer.ReconstructObject(ref value);
        return value!;
    }

    private sealed class Provider(NodeTimeAuditTest test, NetBase netBase) : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(NodeControl))
            {
                return new NodeControl(netBase);
            }
            else if (serviceType == typeof(NetStats))
            {
                return test.CreateStats(netBase);
            }
            else if (serviceType == typeof(NtpCorrection))
            {
                return CreateCorrection(1, LocalHost);
            }

            return default;
        }
    }

    private sealed class NtpServer : IDisposable
    {// A local time server that answers with the time of the request, so the measured offset is about zero.
        private readonly UdpClient udp = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly CancellationTokenSource cancellation = new();

        public NtpServer()
        {
            _ = this.Process();
        }

        public int Port => ((IPEndPoint)this.udp.Client.LocalEndPoint!).Port;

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
                    var response = new byte[48];
                    response[0] = 0x1c; // Version 3, server.
                    response[1] = 1;
                    var transmitted = BinaryPrimitives.ReadUInt64BigEndian(request.Buffer.AsSpan(40));
                    BinaryPrimitives.WriteUInt64BigEndian(response.AsSpan(24), transmitted);
                    BinaryPrimitives.WriteUInt64BigEndian(response.AsSpan(32), transmitted);
                    BinaryPrimitives.WriteUInt64BigEndian(response.AsSpan(40), transmitted);
                    await this.udp.SendAsync(response, request.RemoteEndPoint, cancellationToken);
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
