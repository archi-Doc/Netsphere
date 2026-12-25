// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Net;
using System.Reflection;
using Netsphere;
using Netsphere.Crypto;
using Netsphere.Stats;
using Tinyhand;
using Xunit;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// The node lists of <see cref="NodeControl"/>: what is kept of stored data, what is shown for diagnostics, and when lifeline nodes become active.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class StoredNodeTest
{
    private readonly NetFixture fixture;

    public StoredNodeTest(NetFixture fixture) => this.fixture = fixture;

    [Fact]
    public void StoredNodesThatCannotBeUsedAreRemoved()
    {
        var source = this.CreateNodeControl();
        var lifeline = GetField<LifelineNode.GoshujinClass>(source, "lifelineNodes");
        var active = GetField<ActiveNode.GoshujinClass>(source, "activeNodes");

        // The lists take every node here, as an earlier version or a damaged file could contain it.
        AddLifeline(CreateNode(1));
        AddLifeline(CreateNode(2, false)); // Only an IPv4 address.
        AddLifeline(new NetNode(CreateNode(3).Address, default)); // Without a key.
        AddActive(CreateNode(4));
        AddActive(CreateNode(5, false));
        AddActive(new NetNode(CreateNode(6).Address, default));
        Assert.Equal(3, lifeline.Count);
        Assert.Equal(3, active.Count);

        var restored = this.Restore(TinyhandSerializer.SerializeObject(source));
        Assert.Equal([CreateNode(1).Address], GetField<LifelineNode.GoshujinClass>(restored, "lifelineNodes").Select(x => x.Address));
        Assert.Equal([CreateNode(4).Address], GetField<ActiveNode.GoshujinClass>(restored, "activeNodes").Select(x => x.Address));

        void AddLifeline(NetNode node)
            => new LifelineNode(node).Goshujin = lifeline;

        void AddActive(NetNode node)
        {
            var item = new ActiveNode(node);
            item.ConnectionSucceeded(); // Otherwise it would be removed because it is outdated.
            item.Goshujin = active;
        }
    }

    [Fact]
    public void TheNodesAreShownByTheirState()
    {
        var nodeControl = this.CreateNodeControl();
        var lifeline = GetField<LifelineNode.GoshujinClass>(nodeControl, "lifelineNodes");
        var online = new LifelineNode(CreateNode(1));
        online.Goshujin = lifeline;
        lifeline.OnlineLinkChain.AddFirst(online);
        var offline = new LifelineNode(CreateNode(2));
        offline.Goshujin = lifeline;
        lifeline.OfflineLinkChain.AddFirst(offline);
        var active = new ActiveNode(CreateNode(3));
        active.ConnectionSucceeded();
        active.Goshujin = GetField<ActiveNode.GoshujinClass>(nodeControl, "activeNodes");
        Assert.Equal(1, nodeControl.CountLinfelineOnline);
        Assert.Equal(1, nodeControl.CountLinfelineOffline);
        Assert.False(nodeControl.NoOnlineNode);

        var console = Console.Out;
        var writer = new StringWriter();
        Console.SetOut(writer);
        try
        {
            nodeControl.ShowNodes();
        }
        finally
        {
            Console.SetOut(console);
        }

        // Other tests can write to the console at the same time, so only the order is compared.
        var text = writer.ToString();
        var positions = new[] { "Lifeline Online:", online.ToString(), "Lifeline Offline:", offline.ToString(), "Active:", active.ToString(), }.Select(x => text.IndexOf(x!, StringComparison.Ordinal)).ToArray();
        Assert.DoesNotContain(-1, positions);
        Assert.Equal(positions.Order(), positions);
    }

    [Fact]
    public void LifelineNodesFillTheActiveNodesUntilThereAreEnough()
    {
        var nodeControl = this.CreateNodeControl();
        var lifeline = GetField<LifelineNode.GoshujinClass>(nodeControl, "lifelineNodes");
        for (var i = 0; i < NodeControl.SufficientActiveNodes + 2; i++)
        {
            var node = new LifelineNode(CreateNode(i + 1));
            node.Goshujin = lifeline;
            lifeline.OnlineLinkChain.AddLast(node);
        }

        nodeControl.FromLifelineNodeToActiveNode();
        Assert.Equal(NodeControl.SufficientActiveNodes, nodeControl.CountActive);
        Assert.True(nodeControl.HasSufficientActiveNodes);

        nodeControl.FromLifelineNodeToActiveNode(); // There are enough.
        Assert.Equal(NodeControl.SufficientActiveNodes, nodeControl.CountActive);
    }

    private static NetNode CreateNode(int index, bool ipv6 = true)
    {
        var ipv4Address = IPAddress.Parse($"1.2.3.{index}");
        var address = ipv6 ? new NetAddress(ipv4Address, IPAddress.Parse($"2606:4700:4700::{index}"), 49152) : new NetAddress(ipv4Address, 49152);
        return new(address, SeedKey.New([(byte)index, .. new byte[SeedKeyHelper.SeedSize - 1]], KeyOrientation.Encryption).GetEncryptionPublicKey());
    }

    private static T GetField<T>(object instance, string name)
        => (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

    private NodeControl CreateNodeControl()
        => new(this.fixture.NetUnit.NetBase);

    private NodeControl Restore(byte[] data)
    {
        var restored = this.CreateNodeControl();
        TinyhandSerializer.DeserializeObject(data, ref restored!);
        return restored;
    }
}
