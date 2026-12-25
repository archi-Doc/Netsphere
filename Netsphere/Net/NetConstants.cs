// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere;

/// <summary>
/// Defines protocol limits, timing values, and diagnostic switches.
/// </summary>
public static class NetConstants
{
    /// <summary>
    /// The name of the environment variable that <see cref="NetHelper"/> reads as the target node.
    /// </summary>
    public const string NodeName = "NodeName";

    /// <summary>
    /// The name of the environment variable that holds the secret key of a node.
    /// </summary>
    public const string NodeSecretKeyName = "NodeSecretkey";

    /// <summary>
    /// The name of the environment variable that holds the public key of a node.
    /// </summary>
    public const string NodePublicKeyName = "NodePublickey";

    /// <summary>
    /// The name of the environment variable that holds the secret key for remote operations.
    /// </summary>
    public const string RemoteSecretKeyName = "RemoteSecretkey";

    /// <summary>
    /// The name of the environment variable that holds the public key for remote operations.
    /// </summary>
    public const string RemotePublicKeyName = "RemotePublickey";

    /// <summary>
    /// The maximum size of a UDP datagram in bytes.
    /// </summary>
    public const int MaxPacketLength = 1350; // 1500 - 60 - 8 = 1432 bytes

    /// <summary>
    /// The lowest port that can be specified.
    /// </summary>
    public const int MinPort = 1024;

    /// <summary>
    /// The first ephemeral port.
    /// </summary>
    public const int EphemeralPort = 49152; // Ephemeral port 49152 - 60999

    /// <summary>
    /// The highest port that can be specified. Automatically assigned ports may be higher.
    /// </summary>
    public const int MaxPort = 60999;

    internal const bool EnableOpenSesami = false;
    internal const bool RouteToOwnAddress = true;
    internal const bool LogRelay = false;
    internal const bool LogLowRelay = false;
    internal const bool LogLowLevelNet = false;
    internal const int AckDelayMics = 10_000; // 10ms
    internal const long ConnectionClosedToDisposalMics = 10_000_000; // 10s
    internal const long AcceptedConnectionMarginMics = 2_000_000; // 2s: how much longer than its peer the node that has accepted a connection keeps it while it is idle (the interval of ConnectionTerminal.Clean, and the way of a request or a close frame).
    internal const long ConnectionReleaseMarginMics = ConnectionClosedToDisposalMics + AcceptedConnectionMarginMics + 3_000_000; // 15s: from the end of the retention of an idle server connection to its release (see ConnectionTerminal.Clean, which runs every second).
    internal const int TransmissionTimeoutMics = 5_000_000; // 5s: the minimum time to keep a transmission that makes no progress.
    internal const int TransmissionTimeoutMarginMics = 1_000_000; // 1s: added to ConnectionAgreement.TransmissionTimeout, so that the request itself times out first.
    internal const int TransmissionDisposalMics = 5_000_000; // 5s
    internal const long MaxStreamReadStallMics = 60_000_000; // 60s: how long knocks keep a full stream alive while its reader consumes nothing.
    internal const int WaitIntervalMilliseconds = 200; // 200ms

    internal const int DefaultRetransmissionTimeoutMics = 500_000; // 500ms
    internal const int MaxRetransmissionBackoffMics = 1_000_000; // 1s: the retransmission interval stops growing here, so that a transfer resumes soon after an interruption.
    internal const int SendIntervalMilliseconds = 1;
    internal const int SendIntervalMicroseconds = SendIntervalMilliseconds * 1_000;
    internal const int SendCapacityPerRound = 50;
    internal const int InitialSendStreamDelayMilliseconds = 100;
    internal const int MaxSendStreamDelayMilliseconds = 1_000;
    internal const int StreamCheckIntervalMilliseconds = 1_000; // How often a waiting stream reader checks the connection. Arriving data resumes it at once.

    internal static readonly TimeSpan WaitIntervalTimeSpan = TimeSpan.FromMilliseconds(WaitIntervalMilliseconds);
    internal static readonly TimeSpan DefaultPacketTransmissionTimeout = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan DefaultTransmissionTimeout = TimeSpan.FromSeconds(4);
}
