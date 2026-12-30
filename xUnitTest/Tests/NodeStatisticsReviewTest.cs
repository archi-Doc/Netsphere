// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Net;
using System.Text;
using Arc.Unit;
using Microsoft.Extensions.DependencyInjection;
using Netsphere;
using Netsphere.Crypto;
using Netsphere.Relay;
using Netsphere.Stats;
using Tinyhand;
using Xunit;

namespace xUnitTest.NetsphereTest;

[Collection(NetFixtureCollection.Name)]
public class NodeStatisticsReviewTest
{
    private const ushort Port = 50001;
    private static readonly IPAddress Ipv4 = IPAddress.Parse("8.8.4.4");
    private static readonly IPAddress Ipv6 = IPAddress.Parse("2001:4860:4860::8844");

    private readonly NetFixture fixture;

    public NodeStatisticsReviewTest(NetFixture fixture) => this.fixture = fixture;

    #region NodeControl

    [Fact]
    public void ActiveNodesAreReturnedInRotation()
    {
        var control = this.CreateNodeControl();
        Assert.True(control.NoOnlineNode);
        Assert.False(control.TryGetActiveNode(out _));

        var nodes = Enumerable.Range(1, 3).Select(CreateNode).ToArray();
        foreach (var x in nodes)
        {
            Assert.True(control.TryAddActiveNode(x));
            Assert.False(control.TryAddActiveNode(x)); // Duplicate address
        }

        Assert.False(control.NoOnlineNode);
        Assert.False(control.TryAddActiveNode(new(new(Ipv4, Port), CreateKey(1)))); // Single stack
        Assert.False(control.TryAddActiveNode(new(CreateNode(9).Address, default))); // No public key

        for (var i = 0; i < 6; i++)
        {
            Assert.True(control.TryGetActiveNode(out var node));
            Assert.True(nodes[i % 3].Equals(node));
        }

        for (var i = 4; !control.HasSufficientActiveNodes; i++)
        {
            Assert.True(control.TryAddActiveNode(CreateNode(i)));
        }

        Assert.Equal(NodeControl.SufficientActiveNodes, control.CountActive);
        Assert.False(control.TryAddActiveNode(CreateNode(1000)));
        for (var i = 0; i < 100; i++)
        {
            Assert.True(control.TryGetActiveNode(out _));
        }
    }

    [Fact]
    public void NodeListIsCheckedThroughTheLifelineStates()
    {
        var nodes = Enumerable.Range(1, 3).Select(CreateNode).ToArray();
        var control = this.Create<NodeControl>($"{nodes[0]}, invalid,{nodes[1]},,{nodes[2]},{nodes[0]}");
        Assert.Equal(0, control.CountLinfelineOnline);
        Assert.Equal(0, control.CountLinfelineOffline);

        var uncheckedNodes = new List<NetNode>();
        while (control.TryGetUncheckedLifelineNode(out var x))
        {
            uncheckedNodes.Add(x);
        }

        Assert.Equal(nodes.Select(x => x.ToString()).Order(), uncheckedNodes.Select(x => x.ToString()).Order());
        Assert.False(control.TryGetLifelineOnlineNode(out _));

        // Unchecked -> Online, and also active
        control.ReportLifelineNodeConnection(nodes[0], ConnectionResult.Success);
        control.ReportLifelineNodeConnection(nodes[1], ConnectionResult.Success);
        Assert.Equal(2, control.CountLinfelineOnline);
        Assert.Equal(2, control.CountActive);
        Assert.True(control.TryGetLifelineOnlineNode(out var first));
        Assert.True(control.TryGetLifelineOnlineNode(out var second));
        Assert.True(control.TryGetLifelineOnlineNode(out var third));
        Assert.False(first.Equals(second));
        Assert.True(first.Equals(third));

        // Online -> Offline -> Online
        control.ReportLifelineNodeConnection(nodes[1], ConnectionResult.Failure);
        Assert.Equal(1, control.CountLinfelineOnline);
        Assert.Equal(1, control.CountLinfelineOffline);
        control.ReportLifelineNodeConnection(nodes[1], ConnectionResult.Success);
        Assert.Equal(2, control.CountLinfelineOnline);
        Assert.Equal(0, control.CountLinfelineOffline);

        // Repeated failures remove the node.
        for (var i = 0; i < LifelineNode.ConnectionFailureLimit; i++)
        {
            control.ReportLifelineNodeConnection(nodes[2], ConnectionResult.Failure);
            Assert.Equal(1, control.CountLinfelineOffline);
        }

        control.ReportLifelineNodeConnection(nodes[2], ConnectionResult.Failure);
        Assert.Equal(0, control.CountLinfelineOffline);
        Assert.Equal(2, control.CountLinfelineOnline);
    }

    [Fact]
    public void LifelineNodesAreCheckedAgainAfterLoading()
    {
        var nodes = Enumerable.Range(1, 3).Select(CreateNode).ToArray();
        var listed = CreateNode(4);
        var control = this.Create<NodeControl>(string.Join(',', nodes.AsEnumerable()));
        control.ReportLifelineNodeConnection(nodes[0], ConnectionResult.Success);
        control.ReportLifelineNodeConnection(nodes[1], ConnectionResult.Failure);
        control.ReportActiveNodeConnection(new(new(Ipv4, Port), CreateKey(1)), ConnectionResult.Success); // Single stack
        Assert.Equal(2, control.CountActive);

        var data = TinyhandSerializer.SerializeObject(control);
        var restored = this.Create<NodeControl>(listed.ToString(), data);
        Assert.Equal(1, restored.CountLinfelineOnline);
        Assert.Equal(0, restored.CountLinfelineOffline);
        Assert.Equal(1, restored.CountActive);
        Assert.True(restored.TryGetLifelineOnlineNode(out var online));
        Assert.True(nodes[0].Equals(online));

        var uncheckedNodes = new List<string>();
        while (restored.TryGetUncheckedLifelineNode(out var x))
        {
            uncheckedNodes.Add(x.ToString());
        }

        // The offline node, the node that has not been checked yet, and the node of the option.
        Assert.Equal(new[] { nodes[1].ToString(), nodes[2].ToString(), listed.ToString() }.Order(), uncheckedNodes.Order());
    }

    [Fact]
    public void KeyOfTheNodeListReplacesTheStoredKey()
    {
        var nodes = Enumerable.Range(1, 4).Select(CreateNode).ToArray();
        var control = this.Create<NodeControl>(string.Join(',', nodes.AsEnumerable()));
        control.ReportLifelineNodeConnection(nodes[0], ConnectionResult.Success); // Online and active
        control.ReportLifelineNodeConnection(nodes[1], ConnectionResult.Failure); // Offline
        control.ReportLifelineNodeConnection(nodes[3], ConnectionResult.Success); // The key does not change. nodes[2] is not checked.
        var data = TinyhandSerializer.SerializeObject(control);

        var changed = Enumerable.Range(0, 3).Select(x => new NetNode(nodes[x].Address, CreateKey(101 + x))).ToArray();
        var restored = this.Create<NodeControl>($"{changed[0]},{changed[1]},{changed[2]},{nodes[3]}", data);
        restored.LoadNodeList(); // The unit loads the option again when it is prepared.

        // The connection history belongs to the stored key.
        Assert.Equal(1, restored.CountLinfelineOnline);
        Assert.Equal(0, restored.CountLinfelineOffline);
        Assert.True(restored.TryGetLifelineOnlineNode(out var node));
        Assert.Equal(nodes[3], new NetNode(node));
        Assert.Equal(1, restored.CountActive);
        Assert.True(restored.TryGetActiveNode(out node));
        Assert.Equal(nodes[3], new NetNode(node));

        Assert.Equal(changed.Select(x => x.ToString()).Order(), TakeUncheckedNodes(restored).Order());

        // The node becomes online and active with the new key, and the new key is stored.
        restored.ReportLifelineNodeConnection(changed[0], ConnectionResult.Success);
        Assert.Equal(2, restored.CountLinfelineOnline);
        Assert.Equal(2, restored.CountActive);
        restored = this.Create<NodeControl>(string.Empty, TinyhandSerializer.SerializeObject(restored));
        Assert.Equal(2, restored.CountLinfelineOnline);
        Assert.Equal(2, restored.CountActive);
        Assert.Equal(changed.Skip(1).Select(x => x.ToString()).Order(), TakeUncheckedNodes(restored).Order());
    }

    [Fact]
    public void KeyOfTheNodeListReplacesTheStoredKeyOfAnActiveNode()
    {// The address is stored only in the list of active nodes.
        var node = CreateNode(1);
        var control = this.CreateNodeControl();
        control.ReportActiveNodeConnection(node, ConnectionResult.Success);
        var data = TinyhandSerializer.SerializeObject(control);

        var changed = new NetNode(node.Address, CreateKey(2));
        var restored = this.Create<NodeControl>(changed.ToString(), data);
        Assert.Equal(0, restored.CountActive);
        Assert.Equal([changed.ToString()], TakeUncheckedNodes(restored));

        restored = this.Create<NodeControl>(node.ToString(), data); // Same key
        Assert.Equal(1, restored.CountActive);
    }

    [Fact]
    public void FirstEntryOfADuplicateAddressInTheNodeListIsUsed()
    {
        var first = CreateNode(1);
        var second = new NetNode(first.Address, CreateKey(2));
        var control = this.Create<NodeControl>($"{first},{second}");
        control.ReportLifelineNodeConnection(first, ConnectionResult.Success);
        control.LoadNodeList();

        Assert.Equal(1, control.CountLinfelineOnline); // The history is kept.
        Assert.True(control.TryGetLifelineOnlineNode(out var node));
        Assert.Equal(first, new NetNode(node));
        Assert.Equal(1, control.CountActive);
        Assert.False(control.TryGetUncheckedLifelineNode(out _));
    }

    [Fact]
    public void ActiveNodesAreReportedAndReplaced()
    {
        var control = this.CreateNodeControl();
        var node = CreateNode(1);
        control.ReportActiveNodeConnection(node, ConnectionResult.Failure);
        Assert.Equal(0, control.CountActive);
        control.ReportActiveNodeConnection(node, ConnectionResult.Success);
        control.ReportActiveNodeConnection(node, ConnectionResult.Success);
        Assert.Equal(1, control.CountActive);
        control.ReportActiveNodeConnection(node, ConnectionResult.Failure);
        Assert.Equal(0, control.CountActive);

        // A more recent entry of another node replaces the key of the address, an older one does not.
        var now = Mics.FastCorrected;
        control.ProcessGetActiveNodes(Serialize(node, now - 1_000));
        control.ProcessGetActiveNodes(Serialize(new(node.Address, CreateKey(2)), now - 2_000));
        Assert.Equal(node.PublicKey, GetSingle(control).PublicKey);
        control.ProcessGetActiveNodes(Serialize(new(node.Address, CreateKey(3)), now));
        Assert.Equal(CreateKey(3), GetSingle(control).PublicKey);

        // Broken data does not remove the known nodes.
        control.ProcessGetActiveNodes([]);
        control.ProcessGetActiveNodes([0xc1, 0xff]);
        control.ProcessGetActiveNodes(Serialize(new(node.Address, default), now + 1));
        Assert.Equal(CreateKey(3), GetSingle(control).PublicKey);

        static NetNode GetSingle(NodeControl control)
        {
            Assert.Equal(1, control.CountActive);
            Assert.True(control.TryGetActiveNode(out var node));
            return node;
        }
    }

    [Fact]
    public void RecentActiveNodesAreExchanged()
    {
        const int Extra = 10;

        var control = this.CreateNodeControl();
        var now = Mics.FastCorrected;
        for (var i = 1; i <= NodeControl.MaxActiveNodes + Extra; i++)
        {// The node with the higher number is more recent.
            control.ProcessGetActiveNodes(Serialize(CreateNode(i), now + i));
            Assert.Equal(Math.Min(i, NodeControl.MaxActiveNodes), control.CountActive);
        }

        Assert.False(control.CanAddActiveNode);
        control.ReportActiveNodeConnection(CreateNode(1), ConnectionResult.Success); // The oldest nodes were dropped, and the list is full.
        Assert.Equal(NodeControl.MaxActiveNodes, control.CountActive);

        var memory = control.GetActiveNodes();
        var other = this.CreateNodeControl();
        try
        {
            other.ProcessGetActiveNodes(memory.Span);
        }
        finally
        {
            memory.Return();
        }

        Assert.Equal(NodeControl.GetActiveNodesMax, other.CountActive);
        for (var i = 0; i < NodeControl.GetActiveNodesMax; i++)
        {
            Assert.False(other.TryAddActiveNode(CreateNode(NodeControl.MaxActiveNodes + Extra - i)));
        }

        Assert.True(other.TryAddActiveNode(CreateNode(NodeControl.MaxActiveNodes + Extra - NodeControl.GetActiveNodesMax)));
    }

    [Fact]
    public void OwnNodeIsActiveButNotALifeline()
    {
        var control = this.CreateNodeControl();
        var own = CreateNode(1);
        var singleStack = new NetNode(new(Ipv4, Port), CreateKey(2));
        control.ReportActiveNodeConnection(singleStack, ConnectionResult.Success);
        control.ReportActiveNodeConnection(CreateNode(3), ConnectionResult.Success);

        control.MaintainLifelineNode(own);
        Assert.Equal(3, control.CountActive);
        Assert.False(control.TryAddActiveNode(own));
        Assert.Equal(1, control.CountLinfelineOnline);
        Assert.True(control.TryGetLifelineOnlineNode(out var lifeline));
        Assert.True(CreateNode(3).Equals(lifeline));
        Assert.True(control.CanAddLifelineNode);

        control.MaintainLifelineNode(own); // Nothing to add
        Assert.Equal(3, control.CountActive);
        Assert.Equal(1, control.CountLinfelineOnline);
    }

    [Fact]
    public void LifelineNodesFillTheActiveList()
    {
        var nodes = Enumerable.Range(1, 2).Select(CreateNode).ToArray();
        var control = this.Create<NodeControl>(string.Join(',', nodes.AsEnumerable()));
        foreach (var x in nodes)
        {
            control.ReportLifelineNodeConnection(x, ConnectionResult.Success);
        }

        control.ReportActiveNodeConnection(nodes[0], ConnectionResult.Failure);
        Assert.Equal(1, control.CountActive);
        control.FromLifelineNodeToActiveNode();
        Assert.Equal(2, control.CountActive);
        control.FromLifelineNodeToActiveNode();
        Assert.Equal(2, control.CountActive);
    }

    [Fact]
    public void OutdatedAndInvalidNodesAreRemoved()
    {
        var control = this.Create<NodeControl>(CreateNode(1).ToString());
        control.ReportLifelineNodeConnection(CreateNode(1), ConnectionResult.Success);
        control.ProcessGetActiveNodes(Serialize(CreateNode(2), Mics.FastCorrected - NodeControl.OnlineValidMics - Mics.MicsPerSecond));
        Assert.Equal(2, control.CountActive);
        control.Trim(true, true);
        Assert.Equal(1, control.CountActive);
        Assert.Equal(1, control.CountLinfelineOnline); // Checked within a day
        Assert.False(control.TryGetUncheckedLifelineNode(out _));

        Assert.True(control.TryGetLifelineOnlineNode(out var lifeline));
        ((LifelineNode)lifeline).LastConnectedMics -= NodeControl.LifelineCheckIntervalMics + Mics.MicsPerSecond;
        control.Trim(false, true);
        Assert.Equal(1, control.CountLinfelineOnline);
        control.Trim(true, false);
        Assert.Equal(0, control.CountLinfelineOnline);
        Assert.True(control.TryGetUncheckedLifelineNode(out _));

        control.ReportActiveNodeConnection(new(new(IPAddress.Loopback, Port), CreateKey(3)), ConnectionResult.Success); // Not a public address
        Assert.Equal(2, control.CountActive);
        control.Validate();
        Assert.Equal(1, control.CountActive);
        Assert.True(control.TryGetActiveNode(out var active));
        Assert.True(CreateNode(1).Equals(active));
    }

    #endregion

    #region NetStats

    [Fact]
    public void EndpointFollowsTheRequestedResolution()
    {
        var stats = this.Create<NetStats>();
        var dual = new NetAddress(12, new NetAddress(Ipv4, Ipv6, Port));
        var ipv4Only = new NetAddress(Ipv4, Port);
        var ipv6Only = new NetAddress(Ipv6, Port);

        Assert.True(stats.IsIpv6Supported);
        Check(dual, EndpointResolution.PreferIpv6, Ipv6);
        Check(dual, EndpointResolution.NetAddress, Ipv6);
        Check(dual, EndpointResolution.Ipv4, Ipv4);
        Check(dual, EndpointResolution.Ipv6, Ipv6);
        Check(dual, (EndpointResolution)99, null);
        Check(ipv4Only, EndpointResolution.PreferIpv6, Ipv4);
        Check(ipv4Only, EndpointResolution.Ipv6, null);
        Check(ipv6Only, EndpointResolution.PreferIpv6, Ipv6);
        Check(ipv6Only, EndpointResolution.Ipv4, null);

        stats.Update(new RelayCircuit(this.fixture.NetUnit.NetTerminal, true)); // No IPv6 endpoint has been observed.
        Assert.False(stats.IsIpv6Supported);
        Check(dual, EndpointResolution.PreferIpv6, Ipv4);
        Check(dual, EndpointResolution.Ipv6, Ipv6);
        Check(ipv6Only, EndpointResolution.PreferIpv6, Ipv6);

        void Check(NetAddress address, EndpointResolution resolution, IPAddress? expected)
        {
            Assert.Equal(expected is not null, stats.TryCreateEndpoint(ref address, resolution, out var endpoint));
            Assert.Equal(expected, endpoint.EndPoint?.Address);
            if (expected is not null)
            {
                Assert.Equal(Port, endpoint.EndPoint!.Port);
                Assert.Equal(address.RelayId, endpoint.RelayId);
            }
        }
    }

    [Fact]
    public async Task OwnNodeIsDeterminedFromTheObservedEndpoints()
    {
        var netBase = await this.CreateNetBase(string.Empty, Port);
        var stats = this.CreateStats(netBase);
        var circuit = new RelayCircuit(this.fixture.NetUnit.NetTerminal, true);
        Assert.False(stats.TryGetOwnNetNode(out _));
        Assert.False(stats.GetOwnNetNode().Address.IsValid);
        stats.Update(circuit);
        Assert.Null(stats.OwnNetNode);
        Assert.Equal(NodeType.Unknown, stats.OwnNodeType);

        // Private, loopback, and multicast addresses are not a public address of this node.
        stats.ReportEndpoint(new(IPAddress.Loopback, Port));
        stats.ReportEndpoint(false, new(IPAddress.Parse("192.168.0.1"), Port));
        stats.ReportEndpoint(true, new(IPAddress.Parse("ff02::1"), Port));
        Assert.False(stats.TryGetOwnNetNode(out _));

        for (var i = 0; i < 4; i++)
        {
            stats.ReportEndpoint(new(Ipv4, Port));
            stats.ReportEndpoint(true, new(Ipv6, Port));
            stats.OutboundPort.Add(Port);
        }

        stats.ReportEndpoint(new(Ipv6, Port));
        stats.ReportEndpoint(false, new(Ipv4, Port));
        stats.Update(circuit);
        Assert.True(stats.IsIpv6Supported);
        Assert.Equal(new NetAddress(Ipv4, Ipv6, Port), stats.OwnNetNode?.Address);
        Assert.Equal(netBase.NodePublicKey, stats.OwnNetNode?.PublicKey);
        Assert.True(stats.GetOwnNetNode().Equals(stats.OwnNetNode));
        Assert.Equal(NodeType.Direct, stats.OwnNodeType);
        Assert.True(stats.IsOpenNode);
        Assert.Same(stats.OwnNetNode, stats.PeerNetNode);

        // The packets to this node are sent to the loopback address.
        var address = new NetAddress(Ipv4, Port);
        Assert.True(stats.TryCreateEndpoint(ref address, EndpointResolution.PreferIpv6, out var endpoint));
        Assert.Equal(new(IPAddress.Loopback, Port), endpoint.EndPoint);

        stats.Reset();
        Assert.False(stats.TryGetOwnNetNode(out _));
        stats.Update(circuit);
        Assert.Equal(NodeType.Unknown, stats.OwnNodeType);
        Assert.NotNull(stats.OwnNetNode); // The last known node is kept.
    }

    [Fact]
    public async Task NodeTypeDependsOnTheOutboundPort()
    {
        var stats = this.CreateStats(await this.CreateNetBase(string.Empty, Port));
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(i == 0 ? NodeType.Unknown : NodeType.Cone, stats.GetOwnNodeType());
            stats.OutboundPort.Add(Port + 1);
        }

        Assert.Equal(NodeType.Cone, stats.GetOwnNodeType()); // The router maps the port.

        stats = this.CreateStats(await this.CreateNetBase(string.Empty, 0)); // The port is assigned automatically.
        stats.NodeControl.Validate();
        stats.OutboundPort.Add(0);
        Assert.Equal(NodeType.Cone, stats.GetOwnNodeType());
    }

    [Fact]
    public async Task RelayedNodeIsReachedThroughItsRelay()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var stats = this.CreateStats(await this.CreateNetBase(string.Empty, Port));
        using var connection = await terminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);

        var circuit = new RelayCircuit(terminal, true);
        Assert.Equal("Incoming", circuit.KindText);
        Assert.Equal(RelayResult.Success, await circuit.AddRelay(circuit.NewAssignRelayBlock(), new(RelayResult.Success, 1, 2, 100, 1000, null), connection));
        stats.Update(circuit);
        Assert.Equal((ushort)2, stats.PeerNetNode?.Address.RelayId);
        Assert.Equal(Alternative.Port, stats.PeerNetNode?.Address.Port);
        Assert.Contains("0: ", circuit.UnsafeToString());
        await circuit.Close();
    }

    [Fact]
    public async Task StatisticsAreRestoredAsProvisionalValues()
    {
        var netBase = await this.CreateNetBase(string.Empty, Port);
        var stats = this.CreateStats(netBase);
        for (var i = 0; i < 4; i++)
        {
            stats.ReportEndpoint(new(Ipv4, Port));
            stats.ReportEndpoint(new(Ipv6, Port));
            stats.OutboundPort.Add(Port + 1);
        }

        var data = TinyhandSerializer.SerializeObject(stats);
        var restored = this.Create<NetStats>(netBase, data);
        Assert.Equal(Port, restored.LastPort);
        Assert.True(restored.Ipv4Endpoint.TryGet(out var endpoint, out var isFixed));
        Assert.Equal(new(Ipv4, Port), endpoint);
        Assert.False(isFixed);
        Assert.True(restored.Ipv6Endpoint.TryGet(out endpoint, out _));
        Assert.Equal(new(Ipv6, Port), endpoint);
        Assert.True(restored.OutboundPort.TryGet(out var outboundPort, out _));
        Assert.Equal(Port + 1, outboundPort);

        // The outbound port belongs to the port of this node.
        restored = this.Create<NetStats>(await this.CreateNetBase(string.Empty, Port + 1), data);
        Assert.False(restored.OutboundPort.TryGet(out _, out _));
        Assert.True(restored.Ipv4Endpoint.TryGet(out _, out _));
    }

    #endregion

    private static NetNode CreateNode(int number)
        => new(new NetAddress(new IPAddress([8, 1, (byte)(number >> 8), (byte)number]), IPAddress.Parse($"2001:4860::{number:x}"), Port), CreateKey(number));

    private static EncryptionPublicKey CreateKey(int number)
        => new((ulong)number, 1, 2, 3);

    private static List<string> TakeUncheckedNodes(NodeControl control)
    {
        var list = new List<string>();
        while (control.TryGetUncheckedLifelineNode(out var x))
        {
            list.Add(x.ToString());
        }

        return list;
    }

    private static byte[] Serialize(NetNode node, long lastConnectedMics)
        => TinyhandSerializer.SerializeObject(new ActiveNode(new LifelineNode(node) { LastConnectedMics = lastConnectedMics }));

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
        TinyhandSerializer.ServiceProvider = new StatsProvider(this, netBase);
        if (data is not null)
        {
            return TinyhandSerializer.DeserializeObject<T>(data)!;
        }

        T? value = default;
        TinyhandSerializer.ReconstructObject(ref value);
        return value!;
    }

    private sealed class StatsProvider(NodeStatisticsReviewTest test, NetBase netBase) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(NodeControl) ? new NodeControl(netBase) : test.CreateStats(netBase);
    }
}

public class TrustSourceReviewTest
{
    [Fact]
    public void ValueIsProvisionalUntilItReachesTheThreshold()
    {
        var source = new TrustSource<string?>(8, 3);
        Assert.False(source.TryGet(out _, out var isFixed));
        source.Add("a");
        source.Add("b");
        source.Add("b");
        Assert.True(source.TryGet(out var value, out isFixed));
        Assert.Equal("b", value);
        Assert.False(isFixed);
        Assert.False(source.IsFixed);
        Assert.False(source.TryGetFixed(out _));
        Assert.True(source.IsAboveMinimum);
        Assert.True(source.IsInconsistent);

        source.Add("b");
        Assert.True(source.IsFixed);
        Assert.False(source.IsInconsistent);
        Assert.True(source.TryGetFixed(out value));
        Assert.Equal("b", value);
        Assert.True(source.TryGet(out _, out isFixed));
        Assert.True(isFixed);
    }

    [Fact]
    public void FixedValueChangesOnlyWithSufficientEvidence()
    {
        var source = new TrustSource<string?>(8, 3);
        AddRepeatedly("a", 5);
        AddRepeatedly("b", 3);
        Assert.True(source.TryGetFixed(out var value));
        Assert.Equal("a", value); // Three of eight observations are not enough.

        source.Add("b"); // The oldest observations are dropped.
        source.Add("b"); // Five of eight: the value is no longer trusted, and the observation starts again.
        Assert.False(source.IsFixed);
        Assert.Equal(0, source.Count);

        AddRepeatedly("b", 3);
        Assert.True(source.TryGetFixed(out value));
        Assert.Equal("b", value);

        source.Clear();
        Assert.False(source.IsFixed);
        Assert.False(source.TryGet(out _, out _));
        Assert.Equal(0, source.Count);

        void AddRepeatedly(string? value, int count)
        {
            for (var i = 0; i < count; i++)
            {
                source.Add(value);
            }
        }
    }

    [Fact]
    public void NullIsAnObservationWithoutAValue()
    {
        var source = new TrustSource<string?>(4, 2);
        source.Add(null);
        source.Add(null);
        Assert.True(source.IsFixed); // For example, IPv6 is known to be unavailable.
        Assert.False(source.TryGet(out _, out var isFixed));
        Assert.True(isFixed);
        Assert.False(source.TryGetFixed(out _));

        source.Add(null);
        source.Add("a");
        Assert.True(source.IsFixed);
        source.Add("a");
        source.Add("a"); // Three of four
        Assert.False(source.IsFixed);
        for (var i = 0; i < 4; i++)
        {
            source.Add("a");
        }

        Assert.True(source.TryGetFixed(out var value));
        Assert.Equal("a", value);

        source.Add(null);
        Assert.True(source.IsFixed);
        source.Add(null);
        source.Add(null);
        Assert.False(source.IsFixed);
    }

    [Fact]
    public void DeserializedSourceContinuesToObserve()
    {
        var source = new TrustSource<int>(4, 2);
        source.Add(1);
        source.Add(1);
        source.Add(2);

        var restored = TinyhandSerializer.DeserializeObject<TrustSource<int>>(TinyhandSerializer.SerializeObject(source))!;
        Assert.Equal(3, restored.Count);
        Assert.True(restored.TryGetFixed(out var value));
        Assert.Equal(1, value);

        for (var i = 0; i < 100; i++)
        {
            restored.Add(3);
        }

        Assert.True(restored.TryGetFixed(out value));
        Assert.Equal(3, value);
        Assert.InRange(restored.Count, 1, restored.Capacity);
    }
}
