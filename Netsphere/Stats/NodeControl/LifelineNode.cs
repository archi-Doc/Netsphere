// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere.Crypto;

namespace Netsphere.Stats;

/// <summary>
/// Tracks a bootstrap node's connection history and consecutive failures.
/// </summary>
[TinyhandObject]
[ValueLinkObject(Isolation = IsolationLevel.Serializable)]
public sealed partial class LifelineNode : NetNode
{
    /// <summary>
    /// The number of consecutive failures after which the next failure removes the node.
    /// </summary>
    public const int ConnectionFailureLimit = 3;

    #region FieldAndProperty

    /// <summary>
    /// Gets or sets the time of the last successful connection, in microseconds (UTC).
    /// </summary>
    [Key(2)]
    public long LastConnectedMics { get; set; }

    /// <summary>
    /// Gets or sets the number of consecutive failures.
    /// </summary>
    [Key(3)]
    public int ConnectionFailureCount { get; set; }

    #endregion

    /// <summary>
    /// Initializes a new instance of the <see cref="LifelineNode"/> class.
    /// </summary>
    /// <param name="netNode">The address and public key of the node.</param>
    [Link(Primary = true, Unique = true, Type = ChainType.Unordered, TargetMember = "Address", GenerateValue = false)]
    [Link(Type = ChainType.LinkedList, Name = "UncheckedList", AutoLink = false)]
    [Link(Type = ChainType.LinkedList, Name = "OnlineLink", AutoLink = false)]
    [Link(Type = ChainType.LinkedList, Name = "OfflineLink", AutoLink = false)]
    public LifelineNode(NetNode netNode)
    {
        this.Address = netNode.Address;
        this.PublicKey = netNode.PublicKey;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="LifelineNode"/> class.
    /// </summary>
    /// <param name="netAddress">The address of the node.</param>
    /// <param name="publicKey">The public key of the node.</param>
    public LifelineNode(NetAddress netAddress, EncryptionPublicKey publicKey)
    {
        this.Address = netAddress;
        this.PublicKey = publicKey;
    }

    private LifelineNode()
    {
    }

    /// <summary>
    /// Sets <see cref="LastConnectedMics"/> to the current time and resets the number of failures.
    /// </summary>
    public void ConnectionSucceeded()
    {
        this.LastConnectedMics = Mics.FastCorrected;
        this.ConnectionFailureCount = 0;
    }

    /// <summary>
    /// Increments the number of failures.
    /// </summary>
    /// <returns><see langword="true"/> if the node should be removed.</returns>
    public bool ConnectionFailed()
    {
        return this.ConnectionFailureCount++ >= ConnectionFailureLimit;
    }
}
