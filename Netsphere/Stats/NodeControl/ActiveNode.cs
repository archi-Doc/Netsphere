// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Stats;

/// <summary>
/// Tracks a discovered node and its latest successful connection time.
/// </summary>
[TinyhandObject]
[ValueLinkObject(Integrality = true, Isolation = IsolationLevel.Serializable)]
public sealed partial class ActiveNode : NetNode
{
    /*internal class Integrality : Integrality<ActiveNode.GoshujinClass, ActiveNode>
    {
        public static readonly Integrality Default = new()
        {
            MaxItems = 100,
            RemoveIfItemNotFound = false,
        };

        public override bool Validate(GoshujinClass goshujin, ActiveNode newItem, ActiveNode? oldItem)
        {
            if (!newItem.Address.Validate())
            {
                return false;
            }
            else if (!newItem.Address.IsValidIpv4AndIpv6)
            {
                return false;
            }

            if (oldItem is not null)
            {
                // Console.WriteLine(oldItem.LastConnectedMicsValue);
                if (oldItem.LastConnectedMics >= newItem.LastConnectedMics)
                {
                    return false;
                }
            }

            return true;
        }
    }*/

    /// <summary>
    /// Initializes a new instance of the <see cref="ActiveNode"/> class.
    /// </summary>
    /// <param name="netNode">The address and public key of the node.</param>
    public ActiveNode(NetNode netNode)
    {
        this.Address = netNode.Address;
        this.PublicKey = netNode.PublicKey;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ActiveNode"/> class.
    /// </summary>
    /// <param name="node">The node to copy.</param>
    public ActiveNode(LifelineNode node)
    {
        this.Address = node.Address;
        this.PublicKey = node.PublicKey;
        this.LastConnectedMics = node.LastConnectedMics;
    }

    [Link(Primary = true, Type = ChainType.QueueList, Name = "Get")]
    [Link(Unique = true, Type = ChainType.Unordered, TargetMember = "Address", GenerateValue = false)]
    private ActiveNode()
    {
    }

    /// <summary>
    /// Sets <see cref="LastConnectedMics"/> to the current time.
    /// </summary>
    public void ConnectionSucceeded()
    {
        this.LastConnectedMicsValue = Mics.FastCorrected;
        this.IsVerified = true;
    }

    #region FieldAndProperty

    /// <summary>
    /// Gets the time of the last successful connection, in microseconds (UTC).
    /// </summary>
    [Key(2)]
    [Link(Type = ChainType.ReverseOrdered, Accessibility = ValueLinkAccessibility.Public, GenerateValue = true)]
    public long LastConnectedMics { get; private set; }

    /// <summary>
    /// Gets or sets a value indicating whether this node connected to the node, or the node was added because of its connection to this node. It is not serialized, so a node received from another node is not verified.
    /// </summary>
    [IgnoreMember]
    internal bool IsVerified { get; set; }

    #endregion
}
