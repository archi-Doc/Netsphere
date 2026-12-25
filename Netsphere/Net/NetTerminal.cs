// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Runtime.InteropServices;
using Netsphere.Core;
using Netsphere.Crypto;
using Netsphere.Packet;
using Netsphere.Relay;
using Netsphere.Responder;
using Netsphere.Service;
using Netsphere.Stats;

namespace Netsphere;

/// <summary>
/// Connects to other nodes and accepts connections through a UDP port. Get the instance from the service provider or from <see cref="NetUnit.NetTerminal"/>.
/// </summary>
/// <remarks>A server enables its services with <see cref="Services"/> before clients connect.</remarks>
public class NetTerminal : UnitBase, IUnitPreparable, IUnitExecutable
{
    /// <summary>
    /// The name of the execution group that runs the threads and tasks of the terminal.
    /// </summary>
    public const string GroupName = "Netsphere";

    /// <summary>
    /// Initializes a new instance of the <see cref="NetTerminal"/> class. The service provider creates it.
    /// </summary>
    /// <param name="unitContext">The unit context.</param>
    /// <param name="logUnit">The logging unit.</param>
    /// <param name="netBase">The options and keys of this node.</param>
    /// <param name="netStats">The address statistics.</param>
    /// <param name="relayControl">The rules for providing relays.</param>
    public NetTerminal(UnitContext unitContext, LogUnit logUnit, NetBase netBase, NetStats netStats, IRelayControl relayControl)
        : base(unitContext)
    {
        this.ExecutionGroup = new(unitContext.ExecutionRoot, false, GroupName);
        this.LogUnit = logUnit;
        this.NetBase = netBase;
        this.NetStats = netStats;

        this.NetSender = new(this, this.NetBase, logUnit.RootLogService.GetLogger<NetSender>());
        this.PacketTerminal = new(this.NetBase, this, logUnit.RootLogService.GetLogger<PacketTerminal>());
        this.IncomingCircuit = new(this, true);
        this.OutgoingCircuit = new(this, false);
        this.RelayControl = relayControl;
        this.RelayAgent = new(relayControl, this);
        this.ConnectionTerminal = new(unitContext.ServiceProvider, this);

        this.PacketTransmissionTimeout = NetConstants.DefaultPacketTransmissionTimeout;
    }

    #region FieldAndProperty

    /// <summary>
    /// Gets the execution group that runs the threads and tasks of the terminal.
    /// </summary>
    public ExecutionGroup ExecutionGroup { get; }

    /// <summary>
    /// Gets the state of the terminal.
    /// </summary>
    public UnitState State { get; private set; }

    /// <summary>
    /// Gets a value indicating whether the terminal is running.
    /// </summary>
    public bool IsActive => this.ExecutionGroup.CanContinue && this.State == UnitState.Active;

    /// <summary>
    /// Gets the options and keys of this node.
    /// </summary>
    public NetBase NetBase { get; }

    /// <summary>
    /// Gets a short name of the terminal, used in logs.
    /// </summary>
    public string NetTerminalString => this.IsAlternative ? "Alt" : "Main";

    /// <summary>
    /// Gets the public key that this terminal uses for new connections.
    /// </summary>
    public EncryptionPublicKey NodePublicKey { get; private set; }

    /// <summary>
    /// Gets the observed addresses of this node.
    /// </summary>
    public NetStats NetStats { get; }

    /// <summary>
    /// Gets the handlers of block requests.
    /// </summary>
    public ResponderControl Responders { get; private set; } = default!;

    /// <summary>
    /// Gets the services that are enabled for new connections.
    /// </summary>
    public ServiceControl Services { get; private set; } = default!;

    /// <summary>
    /// Gets the terminal for packets that are exchanged without a connection.
    /// </summary>
    public PacketTerminal PacketTerminal { get; }

    /// <summary>
    /// Gets the relay through which other nodes can reach this node.
    /// </summary>
    public RelayCircuit IncomingCircuit { get; private set; }

    /// <summary>
    /// Gets the chain of relays through which this node can connect to other nodes.
    /// </summary>
    public RelayCircuit OutgoingCircuit { get; private set; }

    /// <summary>
    /// Gets the object that forwards packets when this node is a relay for other nodes.
    /// </summary>
    public RelayAgent RelayAgent { get; private set; }

    /// <summary>
    /// Gets a value indicating whether this is the diagnostic terminal (<see cref="Netsphere.Alternative"/>).
    /// </summary>
    public bool IsAlternative { get; private set; }

    /// <summary>
    /// Gets the UDP port. It is available after the unit has started.
    /// </summary>
    public int Port { get; private set; }

    /// <summary>
    /// Gets the minimum number of relays applied to every connection. It is currently always zero.
    /// </summary>
    public int MinimumNumberOfRelays { get; private set; }

    /// <summary>
    /// Gets how long <see cref="PacketTerminal"/> waits for a response.
    /// </summary>
    public TimeSpan PacketTransmissionTimeout { get; private set; }

    /// <summary>
    /// Gets the rules for providing relays.
    /// </summary>
    public IRelayControl RelayControl { get; private set; }

    internal SeedKey NodeSeedKey { get; private set; } = default!;

    internal NetSender NetSender { get; }

    internal LogUnit LogUnit { get; private set; }

    internal ConnectionTerminal ConnectionTerminal { get; private set; }

    #endregion

    /// <summary>
    /// Waits for 100 milliseconds.
    /// </summary>
    /// <param name="cancellationToken">Stops the wait.</param>
    /// <returns><see langword="false"/> if the wait was canceled or the terminal has stopped.</returns>
    public Task<bool> Delay100ms(CancellationToken cancellationToken = default)
        => this.ExecutionGroup.TryDelay(100, cancellationToken);

    /// <summary>
    /// Selects the IPv4 or IPv6 endpoint of an address. See <see cref="NetStats.TryCreateEndpoint(ref NetAddress, EndpointResolution, out NetEndpoint)"/>.
    /// </summary>
    /// <param name="address">The address.</param>
    /// <param name="endpointResolution">How to select between IPv4 and IPv6.</param>
    /// <param name="endPoint">The endpoint. Its <see cref="IPEndPoint"/> can be shared with other callers and with the connections of the library, and must not be modified.</param>
    /// <returns><see langword="true"/> if the address has a suitable endpoint.</returns>
    public bool TryCreateEndpoint(ref NetAddress address, EndpointResolution endpointResolution, out NetEndpoint endPoint)
        => this.NetStats.TryCreateEndpoint(ref address, endpointResolution, out endPoint);

    /// <summary>
    /// Discards sent packets at random to simulate packet loss. It takes effect only in debug builds of the library.
    /// </summary>
    /// <param name="ratio">The ratio of discarded packets, from 0 to 1.</param>
    public void SetDeliveryFailureRatioForTest(double ratio)
    {
        this.NetSender.SetDeliveryFailureRatio(ratio);
    }

    /// <summary>
    /// Pretends that this number of packets is missing from received data, for testing the retransmission.
    /// </summary>
    /// <param name="gap">The number of packets.</param>
    public void SetReceiveTransmissionGapForTest(uint gap)
    {
        this.ConnectionTerminal.SetReceiveTransmissionGapForTest(gap);
    }

    /// <summary>
    /// Asks a node for its public key without verifying it.
    /// </summary>
    /// <param name="address">The address of the node.</param>
    /// <returns>The node, or <see langword="null"/> if it did not answer or <see cref="NetBase.AllowUnsafeConnection"/> is not <see langword="true"/> on both nodes.</returns>
    /// <remarks>An attacker on the network can answer with another key. Use a <see cref="NetNode"/> obtained through a trusted channel instead.</remarks>
    public async Task<NetNode?> UnsafeGetNetNode(NetAddress address)
    {
        if (!this.NetBase.AllowUnsafeConnection)
        {
            return null;
        }

        var t = await this.PacketTerminal.SendAndReceive<GetInformationPacket, GetInformationPacketResponse>(address, new()).ConfigureAwait(false);
        if (t.Value is null)
        {
            return null;
        }

        if (t.Value.OwnNetNode is not null)
        {
            return t.Value.OwnNetNode;
        }

        return new(address, t.Value.PublicKey);
    }

    /// <summary>
    /// Connects to a node and establishes an encrypted connection.
    /// </summary>
    /// <param name="destination">The address and public key of the node, for example created by <see cref="NetNode.TryParse(ReadOnlySpan{char}, out NetNode, out int, IConversionOptions)"/>.</param>
    /// <param name="mode">Whether to share an existing connection to the node.</param>
    /// <param name="minimumNumberOfRelays">The minimum number of relays of <see cref="OutgoingCircuit"/> to use, or zero to connect directly.</param>
    /// <param name="endpointResolution">How to select between IPv4 and IPv6.</param>
    /// <returns>The connection, or <see langword="null"/> if the node did not answer within about 2 seconds, does not accept connections, or has another public key.</returns>
    /// <remarks>Dispose the connection once for each successful call. Then call <see cref="ClientConnection.GetService{TService}"/>.</remarks>
    public Task<ClientConnection?> Connect(NetNode destination, Connection.ConnectMode mode = Connection.ConnectMode.ReuseIfAvailable, int minimumNumberOfRelays = 0, EndpointResolution endpointResolution = EndpointResolution.PreferIpv6)
        => this.ConnectionTerminal.Connect(destination, mode, minimumNumberOfRelays, endpointResolution);

    /// <summary>
    /// Connects to a node in order to add it to a circuit as its next relay. See <see cref="RelayCircuit.AddRelay(AssignRelayBlock, AssignRelayResponse, ClientConnection)"/>.
    /// </summary>
    /// <param name="destination">The address and public key of the relay node.</param>
    /// <param name="incomingRelay"><see langword="true"/> for <see cref="IncomingCircuit"/>, or <see langword="false"/> for <see cref="OutgoingCircuit"/>.</param>
    /// <param name="targetNumberOfRelays">The current number of relays in the circuit; the connection passes through these relays.</param>
    /// <param name="endpointResolution">How to select between IPv4 and IPv6.</param>
    /// <returns>A new connection, or <see langword="null"/> if the connection failed or the number of relays does not match.</returns>
    /// <remarks>Dispose the connection once after the relay was added. The circuit keeps it open.</remarks>
    public Task<ClientConnection?> ConnectForRelay(NetNode destination, bool incomingRelay, int targetNumberOfRelays, EndpointResolution endpointResolution = EndpointResolution.PreferIpv6)
        => this.ConnectionTerminal.ConnectForRelay(destination, incomingRelay, targetNumberOfRelays, endpointResolution);

    /// <summary>
    /// Connects to an address without knowing its public key. This combines <see cref="UnsafeGetNetNode(NetAddress)"/> and <see cref="Connect(NetNode, Connection.ConnectMode, int, EndpointResolution)"/>.
    /// </summary>
    /// <param name="destination">The address of the node.</param>
    /// <param name="mode">Whether to share an existing connection to the node.</param>
    /// <returns>The connection, or <see langword="null"/>.</returns>
    /// <remarks>The connection is encrypted, but an attacker on the network can impersonate the node. Use this method only for tests or trusted networks.</remarks>
    public async Task<ClientConnection?> UnsafeConnect(NetAddress destination, Connection.ConnectMode mode = Connection.ConnectMode.ReuseIfAvailable)
    {
        var netNode = await this.UnsafeGetNetNode(destination).ConfigureAwait(false);
        if (netNode is null)
        {
            return default;
        }

        return await this.Connect(netNode, mode).ConfigureAwait(false);
    }

    /// <summary>
    /// Changes the secret key of this terminal while it is running. Existing connections are not affected.
    /// </summary>
    /// <param name="nodePrivateKey">The secret key.</param>
    public void SetNodeSeedKey(SeedKey nodePrivateKey)
    {
        this.NodeSeedKey = nodePrivateKey;
        this.NodePublicKey = nodePrivateKey.GetEncryptionPublicKey();
    }

    async Task IUnitPreparable.PrepareAsync(UnitContext unitContext, CancellationToken cancellationToken)
    {
        if (this.Port == 0)
        {
            this.Port = this.NetBase.NetOptions.Port;
        }

        if (!this.IsAlternative)
        {
            this.NodeSeedKey = this.NetBase.NodeSeedKey;
        }
        else
        {
            this.NodeSeedKey = Alternative.SeedKey;
            this.Port = Alternative.Port;
        }

        this.NodePublicKey = this.NodeSeedKey.GetEncryptionPublicKey();
    }

    async Task IUnitExecutable.StartAsync(UnitContext unitContext, CancellationToken cancellationToken)
    {
        this.State = UnitState.Active;

        await this.NetSender.StartAsync(this.ExecutionGroup).ConfigureAwait(false);
    }

    async Task IUnitExecutable.StopAsync(UnitContext unitContext, CancellationToken cancellationToken)
    {
    }

    async Task IUnitExecutable.TerminateAsync(UnitContext unitContext, CancellationToken cancellationToken)
    {
        // Close all connections
        this.State = UnitState.Disposed;

        try
        {
            await this.ConnectionTerminal.Terminate(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            this.NetSender.Stop();
            this.PacketTerminal.Stop();
            this.RelayAgent.Stop();
            this.ExecutionGroup.RequestTermination();
        }
    }

    internal void Initialize(ResponderControl responders, ServiceControl services, bool isAlternative)
    {
        this.Responders = responders;
        this.Services = services;
        this.IsAlternative = isAlternative;

        this.RelayControl.RegisterResponder(this.Responders);
    }

    internal void SetAutoAssignedPort(int port)
    {
        this.Port = port;
        if (!this.IsAlternative)
        {
            this.NetBase.SetAutoAssignedPort(port);
        }
    }

    internal async Task<NetResponse> Wait(Task<NetResponse> task, TimeSpan timeout, CancellationToken cancellationToken)
    {// I don't think this is a smart approach, but...
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            if (task.IsCompletedSuccessfully)
            {
                return task.Result;
            }

            if (!this.IsActive)
            {// NetTerminal
                return new(NetResult.Closed);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var interval = NetHelper.GetWaitInterval(started, timeout);
            if (interval == TimeSpan.Zero)
            {// Timeout
                return new(NetResult.Timeout);
            }

            await ((Task)task).WaitAsync(interval, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    internal void ProcessSend(NetSender netSender)
    {
        // 1st: PacketTerminal (Packets: Connect, Ack, Loss, ...)
        this.PacketTerminal.ProcessSend(netSender);
        if (!netSender.CanSend)
        {
            return;
        }

        // 2nd: AckBuffer (Ack)
        this.ConnectionTerminal.AckQueue.ProcessSend(netSender);
        if (!netSender.CanSend)
        {
            return;
        }

        // 3rd: ConnectionTerminal (SendTransmission/SendGene)
        this.ConnectionTerminal.ProcessSend(netSender);

        // 4th : Relay
        this.RelayAgent.ProcessSend(netSender);
    }

    internal unsafe void ProcessReceive(IPEndPoint endPoint, BytePool.RentedArray toBeShared, int packetSize)
    {// Checked: packetSize
        if (packetSize < PacketHeader.Length || packetSize > NetConstants.MaxPacketLength || packetSize > toBeShared.Array.Length)
        {
            return;
        }

        var currentSystemMics = Mics.FastSystem;
        var rentMemory = toBeShared.AsMemory(0, packetSize);
        var span = rentMemory.Span;

        // PacketHeaderCode
        var netEndpoint = new NetEndpoint(MemoryMarshal.Read<RelayId>(span), endPoint); // SourceRelayId
        var relayNumber = 0;
        var incomingRelay = false;
        var destinationRelayId = MemoryMarshal.Read<RelayId>(span.Slice(sizeof(RelayId))); // DestinationRelayId
        if (destinationRelayId != 0)
        {// Relay
            if (!this.RelayAgent.ProcessRelay(netEndpoint, destinationRelayId, rentMemory, out var decrypted))
            {
                return;
            }

            rentMemory = decrypted;
            span = decrypted.Span;
        }
        else if (netEndpoint.RelayId != 0)
        {// Receive data from relays.
            NetAddress originalAddress;
            var outgoingKey = this.OutgoingCircuit.RelayKey;
            var incomingKey = this.IncomingCircuit.RelayKey;
            if (outgoingKey.NumberOfRelays > 0 && netEndpoint.Equals(outgoingKey.FirstEndpoint))
            {// Outgoing relay
                if (!outgoingKey.TryDecrypt(netEndpoint, ref rentMemory, out originalAddress, out relayNumber))
                {
                    return;
                }

                span = rentMemory.Span;
                var ep2 = this.RelayAgent.GetEndPoint_NotThreadSafe(originalAddress, RelayAgent.EndpointOperation.None);
                netEndpoint = new(originalAddress.RelayId, ep2.EndPoint);
            }
            else if (incomingKey.NumberOfRelays > 0 && netEndpoint.Equals(incomingKey.FirstEndpoint))
            {// Incoming relay
                if (!incomingKey.TryDecrypt(netEndpoint, ref rentMemory, out originalAddress, out relayNumber))
                {
                    return;
                }

                span = rentMemory.Span;
                var ep2 = this.RelayAgent.GetEndPoint_NotThreadSafe(originalAddress, RelayAgent.EndpointOperation.None);
                netEndpoint = new(originalAddress.RelayId, ep2.EndPoint);
                incomingRelay = true;
            }
        }

        if (rentMemory.Length < PacketHeader.Length)
        {
            return;
        }

        // relayNumber: 0 No relay, >0 Outgoing, <0 Incoming

        // Packet type
        span = span.Slice(RelayHeader.RelayIdLength + sizeof(uint));
        var packetType = BitConverter.ToUInt16(span);

        if (packetType < 256)
        {// Packet
            this.PacketTerminal.ProcessReceive(netEndpoint, relayNumber, incomingRelay, destinationRelayId, packetType, rentMemory, currentSystemMics);
        }
        else if (packetType < 511)
        {// Gene
            var outgoingRelay = relayNumber > 0 && !incomingRelay;
            this.ConnectionTerminal.ProcessReceive(netEndpoint, outgoingRelay, packetType, rentMemory);
        }
    }

    internal async Task IntervalTask(CancellationToken cancellationToken)
    {
        this.ConnectionTerminal.Clean();
        this.RelayAgent.Clean();
        this.IncomingCircuit.Clean();
        this.OutgoingCircuit.Clean();

        await this.IncomingCircuit.Maintain(cancellationToken).ConfigureAwait(false);
        await this.OutgoingCircuit.Maintain(cancellationToken).ConfigureAwait(false);
    }
}
