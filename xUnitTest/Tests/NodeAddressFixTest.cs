// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Arc.Unit;
using Microsoft.Extensions.DependencyInjection;
using Netsphere;
using Netsphere.Core;
using Netsphere.Crypto;
using Netsphere.Packet;
using Netsphere.Relay;
using Netsphere.Stats;
using Tinyhand;
using Xunit;

namespace xUnitTest.NetsphereTest;

[Collection(NetFixtureCollection.Name)] // The serializer's service provider, the function for other packet types and the endpoints of the addresses are process-wide.
public class NodeAddressFixTest
{
    private const ushort Port = 50101;
    private static readonly IPAddress Ipv4 = IPAddress.Parse("9.9.9.9");
    private static readonly IPAddress Ipv6 = IPAddress.Parse("2620:fe::fe");

    private readonly NetFixture fixture;

    public NodeAddressFixTest(NetFixture fixture) => this.fixture = fixture;

    private NetBase NetBase => this.fixture.NetUnit.NetBase;

    #region NodeControl

    [Theory]
    [InlineData(false, "9.9.9.9", "2620:fe::9")] // The IPv6 address was renewed.
    [InlineData(false, "9.9.9.10", "2620:fe::fe")] // The IPv4 address changed.
    [InlineData(false, "9.9.9.10", "2620:fe::9")]
    [InlineData(false, "9.9.9.9", null)] // IPv6 is not reported at the moment.
    [InlineData(false, null, "2620:fe::fe")]
    [InlineData(true, "9.9.9.9", "2620:fe::9")]
    [InlineData(true, "9.9.9.9", null)]
    [InlineData(true, null, null)] // The address is not known. This node is still recognized by the key of the NetBase.
    public void OwnNodeWithAPreviousAddressIsNotALifeline(bool nodeKey, string? currentIpv4, string? currentIpv6)
    {// The own node was excluded by its exact address only, so the active entry of its previous address became a lifeline node.
        var control = this.CreateNodeControl();
        var key = nodeKey ? this.NetBase.NodePublicKey : CreateKey(1);
        var previous = new NetNode(new NetAddress(Ipv4, Ipv6, Port), key);
        var current = currentIpv4 is null && currentIpv6 is null ? null : new NetNode(new NetAddress(Parse(currentIpv4), Parse(currentIpv6), Port), key);
        var other = CreateNode(3);
        control.ReportActiveNodeConnection(other, ConnectionResult.Success);

        control.MaintainLifelineNode(previous);
        Assert.Equal(2, control.CountActive);
        Assert.Equal(1, control.CountLinfelineOnline);

        // The address has changed, and the entry of the previous address is still active.
        control.MaintainLifelineNode(current);
        Assert.Equal(current?.Address.IsValidIpv4AndIpv6 == true ? 3 : 2, control.CountActive);
        Assert.Equal(1, control.CountLinfelineOnline);
        Assert.True(control.TryGetLifelineOnlineNode(out var lifeline));
        Assert.True(other.Equals(lifeline)); // Another confirmed node is still added.

        // The previous address returns, and changes again.
        control.MaintainLifelineNode(previous);
        control.MaintainLifelineNode(current);
        Assert.Equal(1, control.CountLinfelineOnline);
        Assert.Equal(0, control.CountLinfelineOffline);
        Assert.False(control.TryGetUncheckedLifelineNode(out _));

        static IPAddress? Parse(string? text)
            => text is null ? null : IPAddress.Parse(text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoredLifelineNodeWithTheKeyOfThisNodeIsRemoved(bool addressKnown)
    {// Data stored by a version that added the previous address of this node contains it as a lifeline node, and nothing removed it.
        using var seedKey = SeedKey.NewEncryption();
        var key = seedKey.GetEncryptionPublicKey();
        var previous = new NetNode(new NetAddress(Ipv4, Ipv6, Port), key);
        var listed = new NetNode(new NetAddress(Ipv4, IPAddress.Parse("2620:fe::9"), Port), key); // The node list names this node itself.
        var other = CreateNode(3);
        var control = this.Create<NodeControl>(await this.CreateNetBase($"{previous},{other}", Port, seedKey), null);
        control.ReportLifelineNodeConnection(previous, ConnectionResult.Success);
        control.ReportLifelineNodeConnection(other, ConnectionResult.Success);
        Assert.Equal(2, control.CountLinfelineOnline);

        var restored = this.Create<NodeControl>(await this.CreateNetBase(listed.ToString(), Port, seedKey), TinyhandSerializer.SerializeObject(control));
        Assert.Equal(2, restored.CountLinfelineOnline);

        restored.MaintainLifelineNode(addressKnown ? new(new NetAddress(Ipv4, IPAddress.Parse("2620:fe::10"), Port), key) : null);
        Assert.Equal(1, restored.CountLinfelineOnline);
        Assert.True(restored.TryGetLifelineOnlineNode(out var lifeline));
        Assert.True(other.Equals(lifeline));
        Assert.False(restored.TryGetUncheckedLifelineNode(out _)); // The listed node is this node as well.

        // A node with another key at one of these addresses is not this node.
        var stranger = new NetNode(previous.Address, CreateKey(5));
        restored.ReportActiveNodeConnection(stranger, ConnectionResult.Success);
        restored.MaintainLifelineNode(null);
        Assert.Equal(2, restored.CountLinfelineOnline);
    }

    [Fact]
    public void GossipDoesNotReplaceTheKeyOfThisNode()
    {// A more recent entry of another node replaced the entry of this node itself, and this node sent the other key for its own address.
        var control = this.CreateNodeControl();
        var own = new NetNode(CreateNode(1).Address, this.NetBase.NodePublicKey);
        control.MaintainLifelineNode(own);
        Assert.Equal(own.PublicKey, GetSingle(control).PublicKey);

        // The sender chooses the time, which wins against the time of the entry.
        control.ProcessGetActiveNodes(Serialize(new(own.Address, CreateKey(9)), Mics.FastCorrected + Mics.FromSeconds(30)));
        Assert.Equal(own.PublicKey, GetSingle(control).PublicKey);
        control.MaintainLifelineNode(own);
        Assert.Equal(own.PublicKey, GetSingle(control).PublicKey);

        // The nodes that ask this node get its key.
        var other = this.CreateNodeControl();
        var memory = control.GetActiveNodes();
        try
        {
            other.ProcessGetActiveNodes(memory.Span);
        }
        finally
        {
            memory.Return();
        }

        Assert.Equal(own.PublicKey, GetSingle(other).PublicKey);

        // An entry with the same key still refreshes the time.
        var time = Mics.FastCorrected + Mics.FromSeconds(40);
        control.ProcessGetActiveNodes(Serialize(own, time));
        Assert.Equal(time, ((ActiveNode)GetSingle(control)).LastConnectedMics);
        Assert.Equal(0, control.CountLinfelineOnline);

        // The entry of another node is replaced as before: its key can have changed.
        var node = CreateNode(2);
        control.ReportActiveNodeConnection(node, ConnectionResult.Success);
        control.ProcessGetActiveNodes(Serialize(new(node.Address, CreateKey(9)), Mics.FastCorrected + Mics.FromSeconds(30)));
        Assert.Equal(2, control.CountActive);
        control.ReportActiveNodeConnection(own, ConnectionResult.Failure);
        Assert.Equal(CreateKey(9), GetSingle(control).PublicKey);
    }

    [Fact]
    public void MaintenanceRestoresTheKeyOfThisNode()
    {// An entry with another key at the address of this node was kept, because the address was present.
        var control = this.CreateNodeControl();
        var own = CreateNode(1); // The key of the node that the caller specifies, which is not the key of the NetBase here.

        // The entry of another node arrives before this node has added itself.
        control.ProcessGetActiveNodes(Serialize(new(own.Address, CreateKey(9)), Mics.FastCorrected - Mics.FromSeconds(1)));
        Assert.Equal(CreateKey(9), GetSingle(control).PublicKey);
        control.MaintainLifelineNode(own);
        Assert.Equal(own.PublicKey, GetSingle(control).PublicKey);

        // It arrives between two calls. Only an entry with the key of the NetBase is protected against it.
        control.ProcessGetActiveNodes(Serialize(new(own.Address, CreateKey(9)), Mics.FastCorrected + Mics.FromSeconds(30)));
        control.MaintainLifelineNode(own);
        Assert.Equal(own.PublicKey, GetSingle(control).PublicKey);
        control.MaintainLifelineNode(own); // Nothing to do
        Assert.Equal(own.PublicKey, GetSingle(control).PublicKey);
        Assert.Equal(0, control.CountLinfelineOnline);

        // The same with a full list: the entry is replaced, not dropped.
        control = this.CreateNodeControl();
        var time = Mics.FastCorrected;
        for (var i = 0; i < NodeControl.MaxActiveNodes; i += NodeControl.GetActiveNodesMax)
        {
            control.ProcessGetActiveNodes(Enumerable.Range(i, NodeControl.GetActiveNodesMax).SelectMany(x => Serialize(new(CreateNode(1 + x).Address, CreateKey(9)), time)).ToArray());
        }

        Assert.False(control.CanAddActiveNode);
        Assert.Equal(CreateKey(9), FindActiveNode(control, own.Address)?.PublicKey);
        control.MaintainLifelineNode(own);
        Assert.Equal(NodeControl.MaxActiveNodes, control.CountActive);
        Assert.Equal(own.PublicKey, FindActiveNode(control, own.Address)?.PublicKey);
        Assert.Equal(CreateKey(9), FindActiveNode(control, CreateNode(2).Address)?.PublicKey); // The entries of the other addresses are not touched.
        Assert.Equal(0, control.CountLinfelineOnline); // They are not confirmed.
    }

    [Fact]
    public void LifelineNodeTakenForACheckIsCheckedAgainAfterLoading()
    {// A node that was taken for a check is in none of the lists. When the data was stored before the result was reported, the node stayed there after loading.
        var nodes = Enumerable.Range(1, 3).Select(CreateNode).ToArray();
        var control = this.Create<NodeControl>(string.Join(',', nodes.AsEnumerable()));
        control.ReportLifelineNodeConnection(nodes[0], ConnectionResult.Success);
        control.ReportLifelineNodeConnection(nodes[1], ConnectionResult.Success);
        control.ReportLifelineNodeConnection(nodes[1], ConnectionResult.Failure); // Offline, with a recent success.
        control.ReportLifelineNodeConnection(nodes[2], ConnectionResult.Success);
        control.ReportLifelineNodeConnection(nodes[2], ConnectionResult.Failure);

        // The offline nodes are checked again after loading. One of them is taken, and the process ends before its result is reported.
        var restored = this.Create<NodeControl>(string.Empty, TinyhandSerializer.SerializeObject(control));
        Assert.Equal(1, restored.CountLinfelineOnline);
        Assert.Equal(0, restored.CountLinfelineOffline);
        Assert.True(restored.TryGetUncheckedLifelineNode(out var taken));

        var again = this.Create<NodeControl>(string.Empty, TinyhandSerializer.SerializeObject(restored));
        Assert.Equal(1, again.CountLinfelineOnline);
        Assert.Equal(0, again.CountLinfelineOffline);
        var uncheckedNodes = new List<string>();
        while (again.TryGetUncheckedLifelineNode(out var x))
        {
            uncheckedNodes.Add(x.ToString());
        }

        Assert.Equal(new[] { nodes[1].ToString(), nodes[2].ToString() }.Order(), uncheckedNodes.Order());
        Assert.Contains(taken.ToString(), uncheckedNodes);

        // The result of the check is recorded as usual.
        again.ReportLifelineNodeConnection(taken, ConnectionResult.Success);
        Assert.Equal(2, again.CountLinfelineOnline);
        again.ReportLifelineNodeConnection(taken, ConnectionResult.Failure);
        Assert.Equal(1, again.CountLinfelineOffline);
    }

    #endregion

    #region NetAddress

    [Fact]
    public void RepeatedConversionsOfAnAddressDoNotAllocate()
    {// Every conversion created an IPEndPoint and an IPAddress: 72 bytes for IPv4, and 112 bytes for IPv6.
        const int Count = 1_000;

        var stats = this.CreateStats(this.NetBase);
        var address = new NetAddress(7, new NetAddress(Ipv4, Ipv6, Port));
        NetEndpoint endpoint = default;
        for (var i = 0; i < 2; i++)
        {// The first conversions create the endpoints.
            Assert.True(address.TryCreateIpv4(ref endpoint));
            Assert.True(address.TryCreateIpv6(ref endpoint));
            Assert.True(stats.TryCreateEndpoint(ref address, EndpointResolution.PreferIpv6, out endpoint));
            Assert.True(stats.TryCreateEndpoint(ref address, EndpointResolution.Ipv4, out endpoint));
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < Count; i++)
        {
            address.TryCreateIpv4(ref endpoint);
            address.TryCreateIpv6(ref endpoint);
            stats.TryCreateEndpoint(ref address, EndpointResolution.PreferIpv6, out endpoint);
            stats.TryCreateEndpoint(ref address, EndpointResolution.Ipv4, out endpoint);
        }

        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Assert.True(allocated < Count, $"{4 * Count} conversions of an address allocated {allocated} bytes."); // Less than a byte for a conversion.
        Assert.Equal(new IPEndPoint(Ipv4, Port), endpoint.EndPoint);
        Assert.Equal((ushort)7, endpoint.RelayId);
    }

    [Fact]
    public void EqualAddressesShareAnEndpointAndKeepTheirRelayId()
    {
        var address = new NetAddress(Ipv4, Ipv6, Port);
        var relayed = new NetAddress(12, address);
        NetEndpoint first = default;
        NetEndpoint second = default;

        Assert.True(address.TryCreateIpv4(ref first));
        Assert.True(relayed.TryCreateIpv4(ref second));
        Assert.Equal(new IPEndPoint(Ipv4, Port), first.EndPoint);
        Assert.Same(first.EndPoint, second.EndPoint);
        Assert.Equal((ushort)0, first.RelayId);
        Assert.Equal((ushort)12, second.RelayId); // The relay id is not a part of the shared endpoint.

        Assert.True(address.TryCreateIpv6(ref first));
        Assert.True(relayed.TryCreateIpv6(ref second));
        Assert.Equal(new IPEndPoint(Ipv6, Port), first.EndPoint);
        Assert.Same(first.EndPoint, second.EndPoint);
        Assert.Equal((ushort)0, first.RelayId);
        Assert.Equal((ushort)12, second.RelayId);

        // The selection of the address family is not a part of it either.
        var stats = this.CreateStats(this.NetBase);
        Assert.True(stats.TryCreateEndpoint(ref relayed, EndpointResolution.Ipv4, out var selected));
        Assert.Equal(AddressFamily.InterNetwork, selected.EndPoint?.AddressFamily);
        Assert.True(stats.TryCreateEndpoint(ref relayed, EndpointResolution.Ipv6, out selected));
        Assert.Same(second.EndPoint, selected.EndPoint);
        Assert.Equal((ushort)12, selected.RelayId);

        // An address without the family is not converted, and the endpoint is left as it is.
        Assert.False(new NetAddress(Ipv4, Port).TryCreateIpv6(ref first));
        Assert.Equal(new IPEndPoint(Ipv6, Port), first.EndPoint);
        Assert.False(new NetAddress(Ipv6, Port).TryCreateIpv4(ref first));
        Assert.False(default(NetAddress).TryCreateIpv4(ref first));
        Assert.False(new NetAddress(Ipv4, Ipv6, 0).TryCreateIpv6(ref first));
        Assert.Equal(new IPEndPoint(Ipv6, Port), first.EndPoint);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddressesThatShareASlotGetTheirOwnEndpoint(bool ipv6)
    {// The endpoints are kept in a table with one endpoint for an index, so two addresses with the same index replace each other.
        var ipAddress = ipv6 ? Ipv6 : Ipv4;
        var first = new NetAddress(Ipv4, Ipv6, Port);
        var endpoint = Convert(first, ipv6);
        Assert.Same(endpoint, Convert(first, ipv6));

        // Search an address that replaces the endpoint of the first one.
        NetAddress second = default;
        for (var port = 1; port < ushort.MaxValue && !second.IsValid; port++)
        {
            var candidate = new NetAddress(first, (ushort)port);
            if (port == Port)
            {
                continue;
            }

            Convert(candidate, ipv6);
            var current = Convert(first, ipv6);
            if (!ReferenceEquals(endpoint, current))
            {
                second = candidate;
            }
        }

        Assert.True(second.IsValid, "No address shares the index of the first one.");
        for (var i = 0; i < 10; i++)
        {
            var endpoint1 = Convert(first, ipv6);
            var endpoint2 = Convert(second, ipv6);
            Assert.Equal(new IPEndPoint(ipAddress, first.Port), endpoint1);
            Assert.Equal(new IPEndPoint(ipAddress, second.Port), endpoint2);
            Assert.Same(endpoint2, Convert(second, ipv6)); // The address that was converted last is kept.
            Assert.NotSame(endpoint1, Convert(first, ipv6)); // The other one was replaced, and gets a new endpoint.
        }
    }

    [Fact]
    public void ModifiedEndpointIsNotReturnedForItsAddress()
    {// The endpoints are shared. One that a caller has modified against the rule must not become the endpoint of the address for everyone.
        var ipv4 = IPAddress.Parse("9.9.9.11");
        var ipv6 = IPAddress.Parse("2620:fe::11");
        var address = new NetAddress(ipv4, ipv6, Port); // Only this test uses the address, so nothing else holds the modified instances.

        var endpoint = Convert(address, false);
        endpoint.Port = Port + 1;
        endpoint = CheckReplaced(endpoint, false);
        endpoint.Address = IPAddress.Parse("9.9.9.12");
        endpoint = CheckReplaced(endpoint, false);
        endpoint.Address = ipv6; // The IPv6 endpoint of the same address is not its IPv4 endpoint.
        endpoint = CheckReplaced(endpoint, false);

        endpoint = Convert(address, true);
        endpoint.Port = Port + 1;
        endpoint = CheckReplaced(endpoint, true);
        endpoint.Address = IPAddress.Parse("2620:fe::12");
        endpoint = CheckReplaced(endpoint, true);
        endpoint.Address = ipv4;
        endpoint = CheckReplaced(endpoint, true);
        endpoint.Address.ScopeId = 3;
        endpoint = CheckReplaced(endpoint, true);
        Assert.Equal(0, endpoint.Address.ScopeId);

        IPEndPoint CheckReplaced(IPEndPoint modified, bool isIpv6)
        {
            var created = Convert(address, isIpv6);
            Assert.NotSame(modified, created);
            Assert.Equal(new IPEndPoint(isIpv6 ? ipv6 : ipv4, Port), created);
            Assert.Same(created, Convert(address, isIpv6));
            return created;
        }
    }

    [Fact]
    public void ConcurrentConversionsReturnTheEndpointOfTheirAddress()
    {// More addresses than the table has places, so the threads replace the endpoints of each other all the time.
        const int Addresses = 1_024;
        const int Rounds = 20;

        var addresses = Enumerable.Range(0, Addresses).Select(i => new NetAddress((ushort)(i & 3), new NetAddress(new IPAddress([9, 9, (byte)(100 + (i >> 8)), (byte)i]), IPAddress.Parse($"2620:fe::1:{i:x}"), (ushort)(Port + (i & 7))))).ToArray();
        var failures = 0;
        Parallel.For(0, 8, thread =>
        {
            for (var round = 0; round < Rounds; round++)
            {
                for (var i = 0; i < Addresses; i++)
                {
                    var address = addresses[(i + (thread * 131)) % Addresses];
                    NetEndpoint endpoint4 = default;
                    NetEndpoint endpoint6 = default;
                    if (!address.TryCreateIpv4(ref endpoint4) ||
                        !address.TryCreateIpv6(ref endpoint6) ||
                        endpoint4.EndPoint?.AddressFamily != AddressFamily.InterNetwork ||
                        endpoint6.EndPoint?.AddressFamily != AddressFamily.InterNetworkV6 ||
                        !address.Equals(endpoint4.EndPoint) ||
                        !address.Equals(endpoint6.EndPoint) ||
                        endpoint4.RelayId != address.RelayId ||
                        endpoint6.RelayId != address.RelayId)
                    {
                        Interlocked.Increment(ref failures);
                    }
                }
            }
        });

        Assert.Equal(0, failures);
    }

    #endregion

    #region NetSocket

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExceptionOfAHandlerDoesNotEndTheReceiveLoop(bool disposedException)
    {// An ObjectDisposedException of a handler was taken for the closed socket: the loop ended, and the node received nothing more on that address family.
        const ulong PacketId = 0x4E6F_6465_4164_6472; // Only this packet makes the function throw.

        var terminal = this.fixture.NetUnit.NetTerminal;
        var socket = new NetSocket(terminal); // A socket with its own receive loop, so the loops of the fixture are not at risk.
        using var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var thrown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = this.NetBase.RespondPacketFunc;
        this.NetBase.SetRespondPacketFunc((packetId, packetType, content) =>
        {// Application code on the receive thread.
            if (packetId != PacketId)
            {
                return default;
            }

            thrown.TrySetResult();
            throw disposedException ? new ObjectDisposedException("An object of the application") : new InvalidOperationException();
        });

        try
        {
            Assert.True(socket.Start(terminal.ExecutionGroup, 0, false, out var port));
            var destination = new IPEndPoint(IPAddress.Loopback, port);
            PacketTerminal.CreatePacket(PacketId, new GetVersionPacket(), out var packet); // A packet type that the library does not handle itself.
            var datagram = packet.Span.ToArray();
            packet.Return();
            await client.SendAsync(datagram, destination, timeout.Token);
            await thrown.Task.WaitAsync(timeout.Token);

            // The loop still receives: a short datagram is returned as a health check.
            byte[] bytes = [1, 2, 3];
            await client.SendAsync(bytes, destination, timeout.Token);
            Assert.Equal(bytes, (await client.ReceiveAsync(timeout.Token)).Buffer);

            // And the next packet reaches the handler again.
            thrown = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await client.SendAsync(datagram, destination, timeout.Token);
            await thrown.Task.WaitAsync(timeout.Token);
        }
        finally
        {
            socket.Stop();
            this.NetBase.RespondPacketFunc = previous;
        }
    }

    #endregion

    private static NetNode CreateNode(int number)
        => new(new NetAddress(new IPAddress([8, 1, (byte)(number >> 8), (byte)number]), IPAddress.Parse($"2001:4860::{number:x}"), Port), CreateKey(number));

    private static EncryptionPublicKey CreateKey(int number)
        => new((ulong)number, 1, 2, 3);

    private static byte[] Serialize(NetNode node, long lastConnectedMics)
        => TinyhandSerializer.SerializeObject(new ActiveNode(new LifelineNode(node) { LastConnectedMics = lastConnectedMics }));

    private static NetNode GetSingle(NodeControl control)
    {
        Assert.Equal(1, control.CountActive);
        Assert.True(control.TryGetActiveNode(out var node));
        return node;
    }

    private static ActiveNode? FindActiveNode(NodeControl control, NetAddress address)
    {
        var activeNodes = (ActiveNode.GoshujinClass)typeof(NodeControl).GetField("activeNodes", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(control)!;
        using (activeNodes.LockObject.EnterScope())
        {
            return activeNodes.AddressChain.TryGetValue(address, out var node) ? node : default;
        }
    }

    private static IPEndPoint Convert(NetAddress address, bool ipv6)
    {
        NetEndpoint endpoint = default;
        Assert.True(ipv6 ? address.TryCreateIpv6(ref endpoint) : address.TryCreateIpv4(ref endpoint));
        Assert.Equal(address.RelayId, endpoint.RelayId);
        return endpoint.EndPoint!;
    }

    private async Task<NetBase> CreateNetBase(string nodeList, int port, SeedKey? seedKey = default)
    {
        var context = this.fixture.NetUnit.ServiceProvider.GetRequiredService<UnitContext>();
        var logUnit = this.fixture.NetUnit.ServiceProvider.GetRequiredService<LogUnit>();
        var netBase = new NetBase(context, logUnit, logUnit.RootLogService);
        netBase.SetOptions(new() { NodeList = nodeList, Port = port });
        if (seedKey is not null)
        {// Otherwise the node gets a new key.
            Assert.True(netBase.SetNodeSeedKey(seedKey));
        }

        await netBase.PrepareAsync(context, TestContext.Current.CancellationToken);
        return netBase;
    }

    private NodeControl CreateNodeControl()
        => new(this.NetBase);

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

    private sealed class StatsProvider(NodeAddressFixTest test, NetBase netBase) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(NodeControl) ? new NodeControl(netBase) : test.CreateStats(netBase);
    }
}
