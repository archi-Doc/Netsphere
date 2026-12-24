// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere.Crypto;
using Netsphere.Packet;

namespace Netsphere;

/// <summary>
/// Holds the options, keys, default limits, and connection context factories of a node. Get the instance from the service provider.
/// </summary>
public class NetBase : UnitBase, IUnitPreparable
{
    /// <summary>
    /// Initializes a new instance of the <see cref="NetBase"/> class. The service provider creates it.
    /// </summary>
    /// <param name="context">The unit context.</param>
    /// <param name="logUnit">The logging unit.</param>
    /// <param name="logService">The service that creates loggers.</param>
    public NetBase(UnitContext context, LogUnit logUnit, ILogService logService)
        : base(context)
    {
        this.LogUnit = logUnit;
        this.LogService = logService;

        this.NetOptions = new();
        this.NewServerConnectionContext = connection => new ServerConnectionContext(connection);
        this.NewClientConnectionContext = connection => new ClientConnectionContext(connection);
    }

    #region FieldAndProperty

    /// <summary>
    /// Gets the logging unit of the application.
    /// </summary>
    public LogUnit LogUnit { get; }

    /// <summary>
    /// Gets the service that creates loggers.
    /// </summary>
    public ILogService LogService { get; }

    /// <summary>
    /// Gets the options passed to <see cref="NetUnit.Product.Run"/>. <see cref="NetOptions.Port"/> is replaced with the assigned port if it was zero.
    /// </summary>
    public NetOptions NetOptions { get; private set; }

    /// <summary>
    /// Gets a value indicating whether <see cref="NetOptions.Port"/> was specified within the permitted range.
    /// </summary>
    public bool IsPortNumberSpecified { get; private set; }

    /// <summary>
    /// Gets or sets a value indicating whether nodes may exchange their public key without verification.
    /// </summary>
    /// <remarks>It must be <see langword="true"/> on both nodes for <see cref="NetTerminal.UnsafeConnect(NetAddress, Connection.ConnectMode)"/>. An attacker on the network can replace a key exchanged this way, so enable it only for tests or trusted networks.</remarks>
    public bool AllowUnsafeConnection { get; set; } = false;

    /// <summary>
    /// Gets or sets the limits given to clients that connect to this node. Change them before clients connect; existing connections keep their limits.
    /// </summary>
    public ConnectionAgreement DefaultAgreement { get; set; } = ConnectionAgreement.Default with { }; // Copy, so that configuring one node does not change the process-wide default.

    /// <summary>
    /// Gets the public key of this node. Clients need it together with the address, as a <see cref="NetNode"/>.
    /// </summary>
    public EncryptionPublicKey NodePublicKey { get; private set; }

    /// <summary>
    /// Gets the secret key of this node.
    /// </summary>
    public SeedKey NodeSeedKey { get; private set; } = default!;

    /// <summary>
    /// Gets a value indicating whether the node key is available, which is the case after the unit has started.
    /// </summary>
    public bool IsValidNodeKey => this.NodeSeedKey is not null;

    internal Func<ServerConnection, ServerConnectionContext> NewServerConnectionContext { get; set; }

    internal Func<ClientConnection, ClientConnectionContext> NewClientConnectionContext { get; set; }

    internal Func<ulong, PacketType, ReadOnlyMemory<byte>, BytePool.RentedMemory?>? RespondPacketFunc { get; set; }

    #endregion

    /// <summary>
    /// Validates the port and creates a node key if none was specified. The unit calls this method.
    /// </summary>
    /// <param name="unitContext">The unit context.</param>
    /// <param name="cancellationToken">Cancels the preparation.</param>
    /// <returns>A completed task.</returns>
    public async Task PrepareAsync(UnitContext unitContext, CancellationToken cancellationToken)
    {
        // Set port number
        this.IsPortNumberSpecified = this.NetOptions.Port >= NetConstants.MinPort &&
            this.NetOptions.Port <= NetConstants.MaxPort;
        if (!this.IsPortNumberSpecified)
        {
            var showWarning = this.NetOptions.Port != 0;

            // Port 0 lets the OS select a currently available port. Picking a random
            // port here can select a reserved/excluded port, especially on Windows.
            this.NetOptions.Port = 0;
            if (showWarning)
            {
                this.LogService.GetWriter<NetBase>(LogLevel.Error)?.Write($"Port number must be between {NetConstants.MinPort} and {NetConstants.MaxPort}");
                this.LogService.GetWriter<NetBase>(LogLevel.Error)?.Write("Port number will be assigned automatically");
            }
        }

        // Node key
        if (this.NodeSeedKey is null)
        {
            this.NodeSeedKey = SeedKey.NewEncryption();
            this.NodePublicKey = this.NodeSeedKey.GetEncryptionPublicKey();
        }
    }

    /// <summary>
    /// Sets a function that answers the packet types which the library does not handle itself, such as <see cref="PacketType.GetVersion"/>.
    /// </summary>
    /// <param name="func">Receives the packet id, the packet type, and the serialized packet. It returns a packet created by <see cref="PacketTerminal.CreatePacket"/>, or <see langword="null"/> to ignore the request.</param>
    /// <remarks>The function runs on the receive thread and must not block. Such packets are neither encrypted nor authenticated.</remarks>
    public void SetRespondPacketFunc(Func<ulong, PacketType, ReadOnlyMemory<byte>, BytePool.RentedMemory?> func)
    {
        this.RespondPacketFunc = func;
    }

    /// <summary>
    /// Applies the options. <see cref="NetUnit.Product.Run"/> calls this method.
    /// </summary>
    /// <param name="netsphereOptions">The options. An empty node name is replaced with a random one, and the secret key is erased after it has been read.</param>
    public void SetOptions(NetOptions netsphereOptions)
    {
        this.NetOptions = netsphereOptions;

        if (string.IsNullOrEmpty(this.NetOptions.NodeName))
        {
            this.NetOptions.NodeName = $"{NetOptions.NodeNamePrefix}{RandomVault.Default.NextUInt32():X8}"; // System.Environment.OSVersion.ToString();
        }

        if (!string.IsNullOrEmpty(this.NetOptions.NodeSecretKey) &&
            (!SeedKey.TryParse(this.NetOptions.NodeSecretKey, out var seedKey) || !this.SetNodeSeedKey(seedKey)))
        {// Clients that know the public key of this node cannot connect to a node with another key.
            this.LogService.GetWriter<NetBase>(LogLevel.Error)?.Write("The node secret key is not valid and is ignored");
        }

        this.NetOptions.NodeSecretKey = string.Empty; // Erase
    }

    /// <summary>
    /// Sets the secret key of this node. Call this method before the unit starts, or specify <see cref="NetOptions.NodeSecretKey"/>.
    /// </summary>
    /// <param name="privateKey">The secret key.</param>
    /// <returns><see langword="true"/> if the key was set; <see langword="false"/> if it is not usable, in which case the node has no key.</returns>
    public bool SetNodeSeedKey(SeedKey privateKey)
    {
        try
        {
            this.NodeSeedKey = privateKey;
            this.NodePublicKey = privateKey.GetEncryptionPublicKey();
            return true;
        }
        catch
        {
            this.NodeSeedKey = default!;
            this.NodePublicKey = default!;
            return false;
        }
    }

    /// <summary>
    /// Serializes the secret key of this node so that the application can store it.
    /// </summary>
    /// <returns>The serialized <see cref="SeedKey"/>. Keep it secret.</returns>
    public byte[] SerializeNodePrivateKey()
    {
        return TinyhandSerializer.Serialize(this.NodeSeedKey);
    }

    internal void SetAutoAssignedPort(int port)
    {
        if (!this.IsPortNumberSpecified)
        {
            this.NetOptions.Port = port;
        }
    }
}
