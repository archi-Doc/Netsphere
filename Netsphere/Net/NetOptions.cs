// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using SimpleCommandLine;

namespace Netsphere;

/// <summary>
/// Configures a node's identity, listening port, and enabled network features.
/// </summary>
[TinyhandObject(ImplicitMemberNameAsKey = true)]
public partial record NetOptions
{
    /// <summary>
    /// The prefix of automatically assigned node names.
    /// </summary>
    public const string NodeNamePrefix = "Ns_";

    /// <summary>
    /// Gets or sets the name reported to nodes that ping this node. A random name is assigned if it is empty.
    /// </summary>
    [SimpleOption("NodeName", Description = "Node name", ReadFromEnvironment = true)]
    public string NodeName { get; set; } = string.Empty;

    // [SimpleOption("address", Description = "Global IP address")]
    // public string Address { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the UDP port, from <see cref="NetConstants.MinPort"/> to <see cref="NetConstants.MaxPort"/>. Zero, the default, lets the operating system assign a port. Servers need a fixed port.
    /// </summary>
    [SimpleOption("Port", Description = "Port number associated with the address", ReadFromEnvironment = true)]
    public int Port { get; set; }

    /// <summary>
    /// Gets or sets the secret key of the node as text (<see cref="Netsphere.Crypto.SeedKey"/>). A new key is created at each start if it is empty or not valid. It is erased after it has been read.
    /// </summary>
    /// <remarks>A server that clients address by a stored <see cref="NetNode"/> needs a permanent key. Create it with <see cref="Netsphere.Crypto.SeedKey.NewEncryption()"/> and <see cref="Netsphere.Crypto.SeedKey.UnsafeToString()"/>, and keep it in a protected configuration.</remarks>
    [SimpleOption("NodeSecretkey", Description = "Node secret key", ReadFromEnvironment = true)]
    public string NodeSecretKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the known nodes that <see cref="Netsphere.Stats.NodeControl"/> starts with, as comma-separated <see cref="NetNode"/> texts.
    /// </summary>
    /// <remarks>The public keys take precedence over the stored state of <see cref="Netsphere.Stats.NodeControl"/>: to change the key of a node, change it here.</remarks>
    [SimpleOption("NodeList", Description = "Node addresses to connect", ReadFromEnvironment = true)]
    public string NodeList { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets an application-defined network number, which is reported to nodes that ping this node.
    /// </summary>
    [SimpleOption("NetsphereId", Description = "Netsphere Id", ReadFromEnvironment = true)]
    public int NetsphereId { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether to answer pings from public addresses. The default is <see langword="true"/>. Pings from private addresses are always answered.
    /// </summary>
    [SimpleOption("Ping", Description = "Enable ping function")]
    public bool EnablePing { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether to accept connections. The default is <see langword="false"/>.
    /// </summary>
    [SimpleOption("Server", Description = "Enable server function")]
    public bool EnableServer { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether to start a second, diagnostic terminal on UDP port 49151, so that a process can connect to itself. The default is <see langword="false"/>. See <see cref="Netsphere.Alternative"/>.
    /// </summary>
    [SimpleOption("Alternative", Description = "Enable alternative (debug) terminal")]
    public bool EnableAlternative { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether the operating system may use a temporary IPv6 address. The default, <see langword="false"/>, binds to a static address if there is one (Windows only).
    /// </summary>
    [SimpleOption("TemporaryIpv6", Description = "Enable temporary Ipv6 address")]
    public bool EnableTemporaryIpv6Address { get; set; } = false;
}
