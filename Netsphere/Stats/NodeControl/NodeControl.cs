// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Text;
using Netsphere.Crypto;
using Tinyhand.IO;

namespace Netsphere.Stats;

/// <summary>
/// Maintains bootstrap and active nodes for discovery and connectivity checks.
/// </summary>
[TinyhandObject(UseServiceProvider = true)]
public sealed partial class NodeControl
{
    /// <summary>
    /// The maximum number of lifeline nodes.
    /// </summary>
    public static readonly int MaxLifelineNodes = 32;

    /// <summary>
    /// The number of lifeline nodes above which offline nodes are removed.
    /// </summary>
    public static readonly int SufficientLifelineNodes = 24;

    /// <summary>
    /// The maximum number of active nodes.
    /// </summary>
    public static readonly int MaxActiveNodes = 256;

    /// <summary>
    /// The number of active nodes above which no unverified nodes are added.
    /// </summary>
    public static readonly int SufficientActiveNodes = 32;

    /// <summary>
    /// The maximum number of nodes returned by <see cref="GetActiveNodes()"/>.
    /// </summary>
    public static readonly int GetActiveNodesMax = 16;

    /// <summary>
    /// The time in microseconds after which a lifeline node must be checked again.
    /// </summary>
    public static readonly long LifelineCheckIntervalMics = Mics.FromDays(1);

    /// <summary>
    /// The time in microseconds after which an active node is removed if there was no successful connection.
    /// </summary>
    public static readonly long OnlineValidMics = Mics.FromMinutes(5);
    private static readonly long FutureConnectedToleranceMics = Mics.FromMinutes(1); // Allows clock skew between nodes.

    /// <summary>
    /// Initializes a new instance of the <see cref="NodeControl"/> class. The service provider creates it.
    /// </summary>
    /// <param name="netBase">The options and keys of this node.</param>
    public NodeControl(NetBase netBase)
    {
        this.netBase = netBase;
    }

    private readonly NetBase netBase;

    #region FieldAndProperty

    [Key(0)]
    private LifelineNode.GoshujinClass lifelineNodes = new(); // this.lifelineNodes.SyncObject

    [Key(1)]
    private ActiveNode.GoshujinClass activeNodes = new(); // this.activeNodes.SyncObject

    // private ActiveNode.GoshujinClass unknownNodes = new(); // this.unknownNodes.SyncObject

    /// <summary>
    /// Gets or sets a node from which the application restores its data. The library does not use it.
    /// </summary>
    [IgnoreMember]
    public NetNode? RestorationNode { get; set; }

    /// <summary>
    /// Gets the number of lifeline nodes that are online.
    /// </summary>
    public int CountLinfelineOnline => this.lifelineNodes.OnlineLinkChain.Count;

    /// <summary>
    /// Gets the number of lifeline nodes that are offline.
    /// </summary>
    public int CountLinfelineOffline => this.lifelineNodes.OfflineLinkChain.Count;

    /// <summary>
    /// Gets the number of active nodes.
    /// </summary>
    public int CountActive => this.activeNodes.Count;

    // public int CountUnknown => this.unknownNodes.Count;

    /// <summary>
    /// Gets a value indicating whether there is room for another lifeline node.
    /// </summary>
    public bool CanAddLifelineNode => this.lifelineNodes.Count < MaxLifelineNodes;

    /// <summary>
    /// Gets a value indicating whether there is room for another active node.
    /// </summary>
    public bool CanAddActiveNode => this.activeNodes.Count < MaxActiveNodes;

    /// <summary>
    /// Gets a value indicating whether there are at least <see cref="SufficientActiveNodes"/> active nodes.
    /// </summary>
    public bool HasSufficientActiveNodes => this.CountActive >= SufficientActiveNodes;

    /// <summary>
    /// Gets a value indicating whether there is neither an active node nor a lifeline node that is online.
    /// </summary>
    public bool NoOnlineNode => this.lifelineNodes.OnlineLinkChain.Count == 0 &&
        this.activeNodes.Count == 0;

    #endregion

    /// <summary>
    /// Writes the nodes to the console for diagnostics.
    /// </summary>
    public void ShowNodes()
    {
        var sb = new StringBuilder();

        using (this.lifelineNodes.LockObject.EnterScope())
        {
            sb.AppendLine("Lifeline Online:");
            foreach (var x in this.lifelineNodes.OnlineLinkChain)
            {
                sb.AppendLine(x.ToString());
            }

            sb.AppendLine("Lifeline Offline:");
            foreach (var x in this.lifelineNodes.OfflineLinkChain)
            {
                sb.AppendLine(x.ToString());
            }
        }

        using (this.activeNodes.LockObject.EnterScope())
        {
            sb.AppendLine("Active:");
            foreach (var x in this.activeNodes.LastConnectedMicsChain)
            {
                sb.AppendLine($"{x.LastConnectedMics.MicsToDateTimeString()} {x.ToString()}");
            }
        }

        Console.WriteLine(sb.ToString());
    }

    /// <summary>
    /// Copies lifeline nodes that are online to the active nodes until there are <see cref="SufficientActiveNodes"/>.
    /// </summary>
    public void FromLifelineNodeToActiveNode()
    {
        if (this.CountActive >= SufficientActiveNodes)
        {// The number of online lifeline nodes is not compared: the active nodes can be other nodes.
            return;
        }

        using (this.lifelineNodes.LockObject.EnterScope())
        {
            using (this.activeNodes.LockObject.EnterScope())
            {
                foreach (var x in this.lifelineNodes.OnlineLinkChain)
                {// Lifeline Online -> Active
                    if (this.activeNodes.AddressChain.ContainsKey(x.Address))
                    {// Duplicate
                        continue;
                    }

                    if (this.CountActive >= SufficientActiveNodes)
                    {
                        return;
                    }

                    var item = new ActiveNode(x);
                    item.Goshujin = this.activeNodes;
                }
            }
        }
    }

    /// <summary>
    /// Maintains the lifeline nodes by adding online nodes to the lifeline and removing offline lifeline nodes if there are sufficient lifeline nodes.
    /// </summary>
    /// <param name="ownNode">The local node to exclude from the lifeline list, or null. It is added to the active nodes with its own key.</param>
    /// <remarks>This node is recognized by its public key as well (the key of <paramref name="ownNode"/> and <see cref="NetBase.NodePublicKey"/>), because its address can change: a node with such a key does not become a lifeline node, and a lifeline node with such a key is removed.</remarks>
    public void MaintainLifelineNode(NetNode? ownNode)
    {
        using (this.lifelineNodes.LockObject.EnterScope())
        {
            using (this.activeNodes.LockObject.EnterScope())
            {
                // Own -> Active
                if (ownNode is not null &&
                    ownNode.Address.IsValidIpv4AndIpv6 &&
                    ownNode.PublicKey.IsValid)
                {
                    if (this.activeNodes.AddressChain.TryGetValue(ownNode.Address, out var existing) &&
                        !existing.PublicKey.Equals(ownNode.PublicKey))
                    {// Another key is stored for the address of this node (an entry from another node can hold it). Nodes that receive it from this node cannot connect.
                        existing.Goshujin = default;
                        existing = default;
                    }

                    if (existing is null &&
                        this.CanAddActiveNode)
                    {
                        var item = new ActiveNode(ownNode);
                        item.ConnectionSucceeded();
                        item.Goshujin = this.activeNodes;
                    }
                }

                // Lifeline with the key of this node -> Remove
                TemporaryList<LifelineNode> ownList = default;
                foreach (var x in this.lifelineNodes)
                {// Data stored by an earlier version can contain this node with a previous address, and a check of it never fails while it reaches this node itself.
                    if (this.IsOwnKey(ownNode, x.PublicKey))
                    {
                        ownList.Add(x);
                    }
                }

                foreach (var x in ownList)
                {
                    x.Goshujin = default;
                }

                // Active -> Lifeline
                foreach (var x in this.activeNodes)
                {
                    if (this.lifelineNodes.AddressChain.ContainsKey(x.Address))
                    {
                        continue;
                    }

                    if (!this.CanAddLifelineNode)
                    {// Stop adding, but still prune offline lifeline nodes below.
                        break;
                    }

                    if (!x.Address.IsValidIpv4AndIpv6 ||
                        ownNode?.Address.Equals(x.Address) == true)
                    {// Non-dual address or own address
                        continue;
                    }

                    if (this.IsOwnKey(ownNode, x.PublicKey))
                    {// This node with another address: the address changes (a renewed IPv6 address, or one family is not reported for a while), and the entry of the previous address stays active.
                        continue;
                    }

                    if (!x.IsVerified)
                    {// Known only from another node. It would be stored as a lifeline node with a successful connection.
                        continue;
                    }

                    var item = new LifelineNode(x.Address, x.PublicKey);
                    item.ConnectionSucceeded();
                    this.lifelineNodes.Add(item);
                    this.lifelineNodes.OnlineLinkChain.AddLast(item);
                }

                // Lifeline offline -> Remove
                TemporaryList<LifelineNode> deleteList = default;
                foreach (var x in this.lifelineNodes.OfflineLinkChain)
                {
                    if ((this.lifelineNodes.Count - deleteList.Count) > SufficientLifelineNodes)
                    {
                        deleteList.Add(x);
                    }
                }

                foreach (var x in deleteList)
                {
                    x.Goshujin = null;
                }
            }
        }
    }

    /// <summary>
    /// Adds a node to the active nodes.
    /// </summary>
    /// <param name="node">The node. It must have public IPv4 and IPv6 addresses.</param>
    /// <returns><see langword="false"/> if the node is not valid or already known, or if there are enough active nodes.</returns>
    public bool TryAddActiveNode(NetNode node)
    {
        if (this.HasSufficientActiveNodes)
        {
            return false;
        }
        else if (!node.Validate() ||
            !node.Address.IsValidIpv4AndIpv6)
        {
            return false;
        }

        using (this.activeNodes.LockObject.EnterScope())
        {
            if (this.activeNodes.AddressChain.ContainsKey(node.Address))
            {
                return false;
            }

            var item = new ActiveNode(node);
            item.ConnectionSucceeded();
            item.Goshujin = this.activeNodes;
        }

        return true;
    }

    /*
    /// <summary>
    /// Tries to add a NetNode from the incoming connection and check the node later.
    /// </summary>
    /// <param name="node">The NetNode to add.</param>
    /// <returns>True if the node was added successfully, false otherwise.</returns>
    public bool TryAddUnknownNode(NetNode node)
    {
        if (this.HasSufficientActiveNodes)
        {
            return false;
        }

        if (this.unknownNodes.Count >= MaxUnknownNodes)
        {
            return false;
        }

        using (this.activeNodes.LockObject.EnterScope())
        {
            if (this.activeNodes.AddressChain.ContainsKey(node.Address))
            {
                return false;
            }
        }

        using (this.unknownNodes.LockObject.EnterScope())
        {
            var item = new ActiveNode(node);
            item.Goshujin = this.unknownNodes;
        }

        return true;
    }*/

    /// <summary>
    /// Takes a lifeline node that must be checked. Connect to it, and call <see cref="ReportLifelineNodeConnection"/>.
    /// </summary>
    /// <param name="node">The node.</param>
    /// <returns><see langword="true"/> if there is such a node.</returns>
    public bool TryGetUncheckedLifelineNode([MaybeNullWhen(false)] out NetNode node)
    {
        node = default;
        using (this.lifelineNodes.LockObject.EnterScope())
        {
            var obj = this.lifelineNodes.UncheckedListChain.First;
            if (obj is null)
            {
                return false;
            }

            node = obj;
            this.lifelineNodes.UncheckedListChain.Remove(obj);
        }

        return true;
    }

    /// <summary>
    /// Gets a lifeline node that is online. Consecutive calls return different nodes.
    /// </summary>
    /// <param name="node">The node.</param>
    /// <returns><see langword="true"/> if there is such a node.</returns>
    public bool TryGetLifelineOnlineNode([MaybeNullWhen(false)] out NetNode node)
    {
        node = default;
        using (this.lifelineNodes.LockObject.EnterScope())
        {
            var obj = this.lifelineNodes.OnlineLinkChain.First;
            if (obj is null)
            {
                return false;
            }

            node = obj;
            this.lifelineNodes.OnlineLinkChain.AddLast(obj);
        }

        return true;
    }

    /// <summary>
    /// Gets an active node at random, preferring nodes that were not returned recently.
    /// </summary>
    /// <param name="node">The node.</param>
    /// <returns><see langword="true"/> if there is an active node.</returns>
    public bool TryGetActiveNode([MaybeNullWhen(false)] out NetNode node)
    {
        node = default;
        using (this.activeNodes.LockObject.EnterScope())
        {
            if (!this.activeNodes.GetChain.TryPeek(out var obj))
            {
                return false;
            }

            var n = RandomVault.Xoshiro.NextInt32(0, this.activeNodes.GetChain.Count >> 2);
            while (n-- > 0)
            {
                obj = obj.GetLink.Next;
                if (obj is null)
                {
                    return false;
                }
            }

            this.activeNodes.GetChain.Remove(obj);
            this.activeNodes.GetChain.Enqueue(obj);
            node = obj;
        }

        return true;
    }

    /*public bool TryGetActiveNode([MaybeNullWhen(false)] out NetNode node)
    {
        node = default;
        using (this.activeNodes.LockObject.EnterScope())
        {
            if (!this.activeNodes.GetChain.TryDequeue(out var obj))
            {
                return false;
            }

            this.activeNodes.GetChain.Enqueue(obj);
            node = obj;
        }

        return true;
    }*/

    /*public bool TryGetUnknownNode([MaybeNullWhen(false)] out NetNode node)
    {
        node = default;
        using (this.unknownNodes.LockObject.EnterScope())
        {
            if (!this.unknownNodes.GetChain.TryPeek(out var obj))
            {
                return false;
            }

            obj.Goshujin = default;
            node = obj;
        }

        return true;
    }*/

    /*public BytePool.RentedMemory DifferentiateActiveNode(ReadOnlyMemory<byte> memory)
    {
        return ActiveNode.Integrality.Default.Differentiate(this.activeNodes, memory);
    }

    public Task<IntegralityResult> IntegrateActiveNode(IntegralityBrokerDelegate brokerDelegate, CancellationToken cancellationToken)
    {
        return ActiveNode.Integrality.Default.Integrate(this.activeNodes, brokerDelegate, cancellationToken);
    }*/

    /// <summary>
    /// Serializes the most recently connected active nodes in order to send them to another node.
    /// </summary>
    /// <returns>The data for <see cref="ProcessGetActiveNodes(ReadOnlySpan{byte})"/>. Return it to the pool after use.</returns>
    public BytePool.RentedMemory GetActiveNodes()
    {
        var writer = TinyhandWriter.CreateFromBytePool();
        try
        {
            using (this.activeNodes.LockObject.EnterScope())
            {
                var count = 0;
                ActiveNode? node = this.activeNodes.LastConnectedMicsChain.First;
                while (count++ < GetActiveNodesMax && node is not null)
                {
                    TinyhandSerializer.SerializeObject(ref writer, node);
                    node = node.LastConnectedMicsLink.Next;
                }
            }

            return writer.FlushAndGetRentMemory();
        }
        finally
        {
            writer.Dispose();
        }
    }

    /// <summary>
    /// Adds the nodes received from another node to the active nodes. Nodes that are not valid are ignored.
    /// </summary>
    /// <param name="span">The data created by <see cref="GetActiveNodes()"/>.</param>
    /// <remarks>A more recent entry replaces the entry of the same address. The entry of this node itself (<see cref="NetBase.NodePublicKey"/>) is the exception: it keeps its key.</remarks>
    public void ProcessGetActiveNodes(ReadOnlySpan<byte> span)
    {
        if (span.Length == 0)
        {
            return;
        }

        var reader = new TinyhandReader(span);
        var ownPublicKey = this.netBase.NodePublicKey; // Not valid until the unit has prepared the key.
        using (this.activeNodes.LockObject.EnterScope())
        {
            try
            {
                var count = 0;
                while (!reader.End && count++ < GetActiveNodesMax)
                {// A node sends at most GetActiveNodesMax nodes. Without the limit, a single message could replace the whole list.
                    var node = TinyhandSerializer.DeserializeObject<ActiveNode>(ref reader);
                    if (node is null || !node.Validate() ||
                        node.LastConnectedMics <= 0 || // Not the time of a connection.
                        node.LastConnectedMics > Mics.FastCorrected + FutureConnectedToleranceMics)
                    {// A gossiped time far in the future would replace the stored key for the address and pin the entry at the head of the list.
                        continue;
                    }

                    if (this.activeNodes.AddressChain.TryGetValue(node.Address, out var item))
                    {// Exists
                        if (ownPublicKey.IsValid &&
                            item.PublicKey.Equals(ownPublicKey) &&
                            !node.PublicKey.Equals(ownPublicKey))
                        {// The entry of this node itself (MaintainLifelineNode() adds it). No other node knows its key better, and this node would send the other key for its own address.
                            continue;
                        }

                        if (item.LastConnectedMics < node.LastConnectedMics)
                        {// Replace
                            node.IsVerified = item.IsVerified && item.PublicKey.Equals(node.PublicKey); // The same node stays verified. With another key, it is a node that this node has not connected to.
                            item.Goshujin = default;
                            node.Goshujin = this.activeNodes;
                        }
                    }
                    else
                    {// New
                        node.Goshujin = this.activeNodes;
                        if (this.activeNodes.Count > MaxActiveNodes)
                        {
                            if (this.activeNodes.LastConnectedMicsChain.Last is { } last)
                            {
                                last.Goshujin = default;
                            }
                        }
                    }
                }
            }
            catch
            {
                return;
            }
        }
    }

    /// <summary>
    /// Updates the lists after a connection to a lifeline node. After repeated failures the node is removed.
    /// </summary>
    /// <param name="node">The node.</param>
    /// <param name="result">The result of the connection.</param>
    public void ReportLifelineNodeConnection(NetNode node, ConnectionResult result)
    {
        using (this.lifelineNodes.LockObject.EnterScope())
        {
            using (this.activeNodes.LockObject.EnterScope())
            {
                var item = this.lifelineNodes.AddressChain.FindFirst(node.Address);
                if (item is not null)
                {// Lifeline nodes
                    if (item.Goshujin is { } g)
                    {
                        g.UncheckedListChain.Remove(item);
                        if (result == ConnectionResult.Success)
                        {// -> Online
                            item.ConnectionSucceeded();
                            g.OnlineLinkChain.AddLast(item);
                            g.OfflineLinkChain.Remove(item);
                        }
                        else
                        {
                            if (item.ConnectionFailed())
                            { // Remove
                                item.Goshujin = default;
                            }
                            else
                            {// -> Offline
                                g.OnlineLinkChain.Remove(item);
                                g.OfflineLinkChain.AddLast(item);
                            }
                        }
                    }
                }

                if (result == ConnectionResult.Success)
                {
                    var item2 = this.activeNodes.AddressChain.FindFirst(node.Address);
                    if (item2 is not null && !item2.PublicKey.Equals(node.PublicKey))
                    {// The entry holds another key for the address (gossip can replace it). The connected node takes its place.
                        item2.Goshujin = default;
                        item2 = default;
                    }

                    if (item2 is not null)
                    {
                        item2.ConnectionSucceeded();
                    }
                    else if (this.CanAddActiveNode)
                    {
                        item2 = new(node);
                        item2.ConnectionSucceeded();
                        item2.Goshujin = this.activeNodes;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Updates the list after a connection to an active node. The node is added after a success and removed after a failure.
    /// </summary>
    /// <param name="node">The node.</param>
    /// <param name="result">The result of the connection.</param>
    public void ReportActiveNodeConnection(NetNode node, ConnectionResult result)
    {
        using (this.activeNodes.LockObject.EnterScope())
        {
            var item = this.activeNodes.AddressChain.FindFirst(node.Address);
            if (item is not null &&
                result == ConnectionResult.Success &&
                !item.PublicKey.Equals(node.PublicKey))
            {// The entry holds another key for the address (gossip can replace it). The connected node takes its place.
                item.Goshujin = default;
                item = default;
            }

            if (item is not null)
            {
                if (result == ConnectionResult.Success)
                {
                    item.ConnectionSucceeded();
                }
                else if (result == ConnectionResult.Failure)
                {
                    item.Goshujin = default;
                }
            }
            else
            {
                if (result == ConnectionResult.Success &&
                    this.CanAddActiveNode)
                {
                    item = new(node);
                    item.ConnectionSucceeded();
                    item.Goshujin = this.activeNodes;
                }
            }
        }
    }

    /// <summary>
    /// Removes nodes that are not valid.
    /// </summary>
    public void Validate()
    {
        using (this.lifelineNodes.LockObject.EnterScope())
        {
            using (this.activeNodes.LockObject.EnterScope())
            {
                this.ValidateInternal();
            }
        }
    }

    /// <summary>
    /// Applies the time limits to the lists. The application calls this method periodically.
    /// </summary>
    /// <param name="trimLifeline"><see langword="true"/> to schedule lifeline nodes for another check (<see cref="LifelineCheckIntervalMics"/>).</param>
    /// <param name="trimActive"><see langword="true"/> to remove outdated active nodes (<see cref="OnlineValidMics"/>).</param>
    public void Trim(bool trimLifeline, bool trimActive)
    {
        using (this.lifelineNodes.LockObject.EnterScope())
        {
            using (this.activeNodes.LockObject.EnterScope())
            {
                this.TrimInternal(trimLifeline, trimActive);
            }
        }
    }

    /// <summary>
    /// Adds the nodes of <see cref="NetOptions.NodeList"/> to the lifeline nodes.
    /// </summary>
    /// <remarks>The public key of the option takes precedence over the stored key: a lifeline node with the same address and another key is replaced and checked again, and such an active node is removed.<br/>
    /// If the option contains an address more than once, the first entry is used.</remarks>
    internal void LoadNodeList()
    {// Load NetOptions.NodeList
        var nodes = this.netBase.NetOptions.NodeList;
        var addresses = new HashSet<NetAddress>();
        using (this.lifelineNodes.LockObject.EnterScope())
        {
            using (this.activeNodes.LockObject.EnterScope())
            {
                foreach (var x in nodes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!NetNode.TryParse(x, out var node, out _) ||
                        !addresses.Add(node.Address))
                    {// Not a node, or a duplicate address. Without the check, entries with different keys would replace each other each time the option is loaded.
                        continue;
                    }

                    if (node.PublicKey.IsValid &&
                        this.activeNodes.AddressChain.TryGetValue(node.Address, out var activeNode) &&
                        !activeNode.PublicKey.Equals(node.PublicKey))
                    {// Another key is stored for the address. The node becomes active again after a connection with the key of the option.
                        activeNode.Goshujin = default;
                    }

                    if (this.lifelineNodes.AddressChain.TryGetValue(node.Address, out var lifelineNode))
                    {
                        if (!node.PublicKey.IsValid ||
                            lifelineNode.PublicKey.Equals(node.PublicKey))
                        {// Keep the node and its connection history.
                            continue;
                        }

                        lifelineNode.Goshujin = default; // Another key is stored for the address. Its connection history does not apply to the key of the option.
                    }

                    // New
                    var item = new LifelineNode(node);
                    this.lifelineNodes.Add(item);
                    this.lifelineNodes.UncheckedListChain.AddFirst(item);
                }
            }
        }
    }

    [TinyhandOnDeserialized]
    private void OnAfterDeserialize()
    {
        using (this.lifelineNodes.LockObject.EnterScope())
        {
            TemporaryList<LifelineNode> deleteList = default;
            foreach (var x in this.lifelineNodes)
            {
                if (!x.Address.IsValidIpv4AndIpv6)
                {
                    deleteList.Add(x);
                }
            }

            foreach (var x in deleteList)
            {
                x.Goshujin = default;
            }
        }

        using (this.activeNodes.LockObject.EnterScope())
        {
            TemporaryList<ActiveNode> deleteList = default;
            foreach (var x in this.activeNodes)
            {
                if (!x.Address.IsValidIpv4AndIpv6)
                {
                    deleteList.Add(x);
                }
            }

            foreach (var x in deleteList)
            {
                x.Goshujin = default;
            }
        }

        this.LoadNodeList();
        this.Prepare();
    }

    [TinyhandOnReconstructed]
    private void OnAfterReconstruct()
    {
        this.LoadNodeList();
    }

    private void Prepare()
    {
        TemporaryList<LifelineNode> offlineToUnchecked = default;
        foreach (var x in this.lifelineNodes.OfflineLinkChain)
        {// Offline -> Unchecked
            offlineToUnchecked.Add(x);
        }

        foreach (var x in offlineToUnchecked)
        {
            this.lifelineNodes.OfflineLinkChain.Remove(x);
            this.lifelineNodes.UncheckedListChain.AddFirst(x);
        }

        foreach (var x in this.lifelineNodes)
        {
            if (!x.UncheckedListLink.IsLinked &&
                !x.OnlineLinkLink.IsLinked &&
                !x.OfflineLinkLink.IsLinked)
            {// In no list -> Unchecked. The node was taken for a check when the data was stored, and the result was not reported. Nothing else would return it or remove it.
                this.lifelineNodes.UncheckedListChain.AddFirst(x);
            }
        }

        this.ValidateInternal();
        this.TrimInternal(true, true);
    }

    private bool IsOwnKey(NetNode? ownNode, EncryptionPublicKey publicKey)
    {// This node has the key of the NetBase, and the key of the node that the caller specified. A key that is not valid is not compared: the key of the NetBase is not set before the unit is prepared, and it would match every node without a key.
        var nodePublicKey = this.netBase.NodePublicKey;
        return (nodePublicKey.IsValid && publicKey.Equals(nodePublicKey)) ||
            (ownNode is not null && ownNode.PublicKey.IsValid && publicKey.Equals(ownNode.PublicKey));
    }

    private void TrimInternal(bool trimLifeline, bool trimActive)
    {
        if (trimLifeline)
        {
            var range = MicsRange.FromPastToFastCorrected(LifelineCheckIntervalMics);
            foreach (var x in this.lifelineNodes)
            {
                if (!range.IsWithin(x.LastConnectedMics) &&
                    x.Goshujin is { } g)
                {// Online/Offline -> Unchecked
                    g.UncheckedListChain.AddFirst(x);
                    g.OnlineLinkChain.Remove(x);
                    g.OfflineLinkChain.Remove(x);
                }
            }
        }

        if (trimActive)
        {
            var now = Mics.FastCorrected;
            var range = new MicsRange(now - OnlineValidMics, now + FutureConnectedToleranceMics); // ProcessGetActiveNodes() accepts a time within the same tolerance.
            TemporaryList<ActiveNode> deleteList = default;
            foreach (var x in this.activeNodes)
            {
                if (!range.IsWithin(x.LastConnectedMics))
                {
                    deleteList.Add(x);
                }
            }

            foreach (var x in deleteList)
            {
                x.Goshujin = default;
            }
        }
    }

    private void ValidateInternal()
    {
        // Validate nodes.
        List<LifelineNode>? lifelineList = default;
        foreach (var x in this.lifelineNodes)
        {
            if (!x.Validate())
            {
                lifelineList ??= new();
                lifelineList.Add(x);
            }
        }

        if (lifelineList is not null)
        {
            foreach (var x in lifelineList)
            {
                x.Goshujin = null;
            }
        }

        List<ActiveNode>? onlineList = default;
        foreach (var x in this.activeNodes)
        {
            if (!x.Validate())
            {
                onlineList ??= new();
                onlineList.Add(x);
            }
        }

        if (onlineList is not null)
        {
            foreach (var x in onlineList)
            {
                x.Goshujin = null;
            }
        }
    }
}
