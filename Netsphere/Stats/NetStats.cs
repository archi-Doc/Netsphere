// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics.CodeAnalysis;
using Netsphere.Crypto;
using Netsphere.Relay;

namespace Netsphere.Stats;

/// <summary>
/// Tracks observed addresses, connectivity, and node discovery information.
/// </summary>
[TinyhandObject(UseServiceProvider = true, LockMemberName = "lockObject")]
public sealed partial class NetStats
{
    /// <summary>
    /// The recommended name of the file in which the application stores this object with Tinyhand.
    /// </summary>
    public const string Filename = "NetStat.tinyhand";

    private const int EndpointTrustCapacity = 32;
    private const int EndpointTrustMinimum = 4;

    /// <summary>
    /// Initializes a new instance of the <see cref="NetStats"/> class. The service provider creates it.
    /// </summary>
    /// <param name="logger">The logger.</param>
    /// <param name="netBase">The options and keys of this node.</param>
    /// <param name="nodeControl">The lists of known nodes.</param>
    public NetStats(ILogger<NetStats> logger, NetBase netBase, NodeControl nodeControl)
    {
        this.logger = logger;
        this.netBase = netBase;
        this.NodeControl = nodeControl;
    }

    #region FieldAndProperty

    // [Key(0)]
    // public long LastMics { get; private set; }

    /// <summary>
    /// Gets the lists of known nodes.
    /// </summary>
    [Key(1)]
    public NodeControl NodeControl { get; private set; }

    [Key(2)]
    private IPEndPoint? lastIpv4Endpoint;

    [Key(3)]
    private IPEndPoint? lastIpv6Endpoint;

    [Key(4)]
    private int lastOutboundPort;

    /// <summary>
    /// Gets the UDP port at the time when this object was stored.
    /// </summary>
    [Key(5)]
    public int LastPort { get; private set; }

    /// <summary>
    /// Gets a value indicating whether IPv6 is used. It is updated by <see cref="Update(RelayCircuit)"/>.
    /// </summary>
    [IgnoreMember]
    public bool IsIpv6Supported { get; private set; } = true;

    /// <summary>
    /// Gets the public address and key of this node, or <see langword="null"/> if the address is unknown. It is updated by <see cref="Update(RelayCircuit)"/>.
    /// </summary>
    [IgnoreMember]
    public NetNode? OwnNetNode { get; private set; }

    /// <summary>
    /// Gets the reachability of this node. It is updated by <see cref="Update(RelayCircuit)"/>.
    /// </summary>
    [IgnoreMember]
    public NodeType OwnNodeType { get; private set; }

    /// <summary>
    /// Gets the node that other nodes should connect to, or <see langword="null"/> if this node cannot be reached. It is the address of the relay if there is an incoming circuit.
    /// </summary>
    [IgnoreMember]
    public NetNode? PeerNetNode { get; private set; }

    /// <summary>
    /// Gets a value indicating whether other nodes can reach this node directly.
    /// </summary>
    public bool IsOpenNode => this.OwnNodeType == NodeType.Direct;

    /// <summary>
    /// Gets a value indicating whether a direct connection from another node was confirmed. The library does not set it yet.
    /// </summary>
    [IgnoreMember]
    public bool DirectConfirmed { get; private set; }

    /// <summary>
    /// Gets the IPv4 endpoints of this node reported by other nodes.
    /// </summary>
    [IgnoreMember]
    public TrustSource<IPEndPoint?> Ipv4Endpoint { get; private set; } = new(EndpointTrustCapacity, EndpointTrustMinimum);

    /// <summary>
    /// Gets the IPv6 endpoints of this node reported by other nodes.
    /// </summary>
    [IgnoreMember]
    public TrustSource<IPEndPoint?> Ipv6Endpoint { get; private set; } = new(EndpointTrustCapacity, EndpointTrustMinimum);

    /// <summary>
    /// Gets the UDP ports of this node seen by other nodes, which can differ from <see cref="NetOptions.Port"/> behind a NAT. The application adds them, for example from the port of <see cref="Netsphere.Packet.PingPacketResponse.SourceEndpoint"/>.
    /// </summary>
    [IgnoreMember]
    public TrustSource<int> OutboundPort { get; private set; } = new(EndpointTrustCapacity, EndpointTrustMinimum);

    /// <summary>
    /// Gets the loopback endpoint of this node.
    /// </summary>
    public IPEndPoint Ipv4Loopback => this.ipv4Loopback ??= new(IPAddress.Loopback, (ushort)this.netBase.NetOptions.Port);

    // public IPEndPoint Ipv6Loopback => this.ipv6Loopback ??= new(IPAddress.IPv6Loopback, (ushort)this.netBase.NetOptions.Port);

    private readonly Lock lockObject = new();
    private readonly ILogger logger;
    private readonly NetBase netBase;
    private int ownNetNodeCount;
    private IPEndPoint? ipv4Loopback;
    // private IPEndPoint? ipv6Loopback;

    #endregion

    /// <summary>
    /// Selects the IPv4 or IPv6 endpoint of an address. The address of this node is replaced with the loopback address.
    /// </summary>
    /// <param name="address">The address.</param>
    /// <param name="endpointResolution">How to select between IPv4 and IPv6. IPv6 is preferred only while <see cref="IsIpv6Supported"/> is <see langword="true"/>.</param>
    /// <param name="endPoint">The endpoint.</param>
    /// <returns><see langword="true"/> if the address has a suitable endpoint.</returns>
    public bool TryCreateEndpoint(ref NetAddress address, EndpointResolution endpointResolution, out NetEndpoint endPoint)
    {
        if (NetConstants.RouteToOwnAddress &&
              this.OwnNetNode?.Address.EqualsIpv4OrIpv6(address) == true)
        {// Route to own address
            /*if (endpointResolution == EndpointResolution.PreferIpv6)
            { // IPv6 loopback address did not work properly in my environment.
                endPoint = new(address.RelayId, this.Ipv6Loopback);
                return true;
            }
            else*/
            {
                endPoint = new(address.RelayId, this.Ipv4Loopback);
                return true;
            }
        }

        endPoint = default;
        if (endpointResolution == EndpointResolution.PreferIpv6 ||
            endpointResolution == EndpointResolution.NetAddress)
        {
            if (this.IsIpv6Supported || !address.IsValidIpv4)
            {// Ipv6 supported or Ipv6 only
                address.TryCreateIpv6(ref endPoint);
                if (endPoint.IsValid)
                {
                    return true;
                }
            }

            // Ipv4
            return address.TryCreateIpv4(ref endPoint);
        }
        else if (endpointResolution == EndpointResolution.Ipv4)
        {
            return address.TryCreateIpv4(ref endPoint);
        }
        else if (endpointResolution == EndpointResolution.Ipv6)
        {
            return address.TryCreateIpv6(ref endPoint);
        }
        else
        {
            return false;
        }
    }

    /// <summary>
    /// Determines the reachability of this node from the ports reported by other nodes.
    /// </summary>
    /// <returns>The reachability.</returns>
    public NodeType GetOwnNodeType()
    {
        if (this.OutboundPort.TryGet(out var port, out _))
        {
            return (port == this.netBase.NetOptions.Port && this.netBase.IsPortNumberSpecified)
                ? NodeType.Direct
                : NodeType.Cone;
        }
        else if (this.OutboundPort.IsInconsistent)
        {
            return NodeType.Symmetric;
        }

        return NodeType.Unknown;
    }

    /// <summary>
    /// Creates a node from the reported addresses, even if there are none.
    /// </summary>
    /// <returns>The node, which is not valid if the address is unknown.</returns>
    public NetNode GetOwnNetNode()
    {
        this.Ipv4Endpoint.TryGet(out var ipv4, out _);
        this.Ipv6Endpoint.TryGet(out var ipv6, out _);
        var address = new NetAddress(ipv4?.Address, ipv6?.Address, (ushort)this.netBase.NetOptions.Port);
        return new(address, this.netBase.NodePublicKey);
    }

    /// <summary>
    /// Gets the address of this node from the reports of other nodes.
    /// </summary>
    /// <param name="netNode">The node.</param>
    /// <returns><see langword="true"/> if an address was reported.</returns>
    public bool TryGetOwnNetNode([MaybeNullWhen(false)] out NetNode netNode)
    {
        var validIpv4 = this.Ipv4Endpoint.TryGet(out var ipv4, out _);
        var validIpv6 = this.Ipv6Endpoint.TryGet(out var ipv6, out _);
        if (validIpv4 || validIpv6)
        {
            netNode = new(new NetAddress(ipv4?.Address, ipv6?.Address, (ushort)this.netBase.NetOptions.Port), this.netBase.NodePublicKey);
            return true;
        }

        netNode = default;
        return false;
    }

    /// <summary>
    /// Removes all reports, for example after the network has changed.
    /// </summary>
    public void Reset()
    {
        this.Ipv4Endpoint.Clear();
        this.Ipv6Endpoint.Clear();
        this.OutboundPort.Clear();
    }

    /// <summary>
    /// Updates the properties of this node from the reports. The library calls it every second.
    /// </summary>
    /// <param name="incomingCircuit">The incoming circuit (<see cref="NetTerminal.IncomingCircuit"/>).</param>
    public void Update(RelayCircuit incomingCircuit)
    {
        this.IsIpv6Supported = this.Ipv6Endpoint.TryGet(out _, out _);

        if (this.OwnNetNode is null ||
            this.ownNetNodeCount++ >= 10)
        {
            this.ownNetNodeCount = 0;
            if (this.TryGetOwnNetNode(out var netNode))
            {
                this.OwnNetNode = netNode;
            }
        }

        this.OwnNodeType = this.GetOwnNodeType();

        if (this.IsOpenNode)
        {
            this.PeerNetNode = this.OwnNetNode;
        }

        if (incomingCircuit.IsIncoming &&
            incomingCircuit.TryGetOutermostAddress(out var address))
        {
            this.PeerNetNode = new(address, this.netBase.NodePublicKey);
        }
    }

    /// <summary>
    /// Reports the endpoint of this node as seen by another node, or its absence.
    /// </summary>
    /// <param name="isIpv6"><see langword="true"/> if the query used IPv6.</param>
    /// <param name="endpoint">The endpoint, for example <see cref="Netsphere.Packet.PingPacketResponse.SourceEndpoint"/>, or <see langword="null"/> if the query failed. Endpoints that are not public are ignored.</param>
    public void ReportEndpoint(bool isIpv6, IPEndPoint? endpoint)
    {
        if (endpoint is not null &&
            !NetAddress.Validate(endpoint.Address))
        {
            return;
        }

        if (isIpv6)
        {
            this.Ipv6Endpoint.Add(endpoint);
        }
        else
        {
            this.Ipv4Endpoint.Add(endpoint);
        }
    }

    /// <summary>
    /// Reports the endpoint of this node as seen by another node.
    /// </summary>
    /// <param name="endpoint">The endpoint, for example <see cref="Netsphere.Packet.PingPacketResponse.SourceEndpoint"/>. Endpoints that are not public are ignored.</param>
    public void ReportEndpoint(IPEndPoint endpoint)
    {
        if (!NetAddress.Validate(endpoint.Address))
        {
            return;
        }

        if (endpoint.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            this.Ipv6Endpoint.Add(endpoint);
        }
        else if (endpoint.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            this.Ipv4Endpoint.Add(endpoint);
        }
    }

    /// <summary>
    /// Sets <see cref="OwnNetNode"/> for tests.
    /// </summary>
    /// <param name="address">The address.</param>
    /// <param name="publicKey">The public key.</param>
    public void SetOwnNetNodeForTest(NetAddress address, EncryptionPublicKey publicKey)
    {
        this.OwnNetNode = new(address, publicKey);
    }

    [TinyhandOnSerializing]
    private void OnSerializing()
    {
        // this.LastMics = Mics.GetUtcNow();
        this.LastPort = this.netBase.NetOptions.Port;

        this.Ipv4Endpoint.TryGet(out this.lastIpv4Endpoint, out _);
        this.Ipv6Endpoint.TryGet(out this.lastIpv6Endpoint, out _);
        this.OutboundPort.TryGet(out this.lastOutboundPort, out _);
    }

    [TinyhandOnDeserialized]
    private void OnDeserialized()
    {
        if (this.LastPort == this.netBase.NetOptions.Port &&
            this.lastOutboundPort != 0)
        {
            this.OutboundPort.Add(this.lastOutboundPort);
        }

        if (this.lastIpv4Endpoint is not null)
        {
            this.Ipv4Endpoint.Add(this.lastIpv4Endpoint);
        }

        if (this.lastIpv6Endpoint is not null)
        {
            this.Ipv6Endpoint.Add(this.lastIpv6Endpoint);
        }

        /*var utcNow = Mics.GetUtcNow();
        var range = new MicsRange(utcNow - Mics.FromMinutes(1), utcNow);
        if (!range.IsWithin(this.LastMics))
        {
            this.Reset();
        }*/
    }
}
