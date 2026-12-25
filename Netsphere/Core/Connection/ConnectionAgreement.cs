// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Runtime.CompilerServices;

namespace Netsphere;

/// <summary>
/// Defines the transmission limits and capabilities of a connection.
/// </summary>
[TinyhandObject]
public partial record ConnectionAgreement
{
    /// <summary>
    /// Provides the default values. Do not modify this shared instance; configure <see cref="NetBase.DefaultAgreement"/> instead.
    /// </summary>
    public static readonly ConnectionAgreement Default = new();
    internal const ulong UpdateId = 0x54074a0294a59b25;
    internal const ulong BidirectionalId = 0x7432bf385bf192da;
    internal const ulong AuthenticationTokenId = 0xa0637663baed28e9;
    internal static readonly TimeSpan MaxTransmissionTimeout = TimeSpan.FromDays(24); // Waits are limited to int.MaxValue milliseconds (24.8 days).

    /// <summary>
    /// Initializes a new instance of the <see cref="ConnectionAgreement"/> class. It has the default values described by each property.
    /// </summary>
    public ConnectionAgreement()
    {
        this.MaxTransmissions = 4; // 4 transmissions
        this.MaxBlockSize = 4 * 1024 * 1024; // 4MB
        this.MaxStreamLength = 0; // Disabled
        this.StreamBufferSize = 8 * 1024 * 1024; // 8MB
        this.EnableBidirectionalConnection = false; // Bidirectional communication is not allowed
        this.MinimumConnectionRetentionMics = Mics.FromSeconds(5); // 5 seconds
        this.TransmissionTimeout = NetConstants.DefaultTransmissionTimeout; // 4 seconds
    }

    /// <summary>
    /// Gets or sets the maximum number of concurrent transmissions per connection.
    /// </summary>
    [Key(0)]
    public uint MaxTransmissions { get; set; }

    /// <summary>
    /// Gets or sets the maximum serialized block size in bytes, including serialization headers.
    /// </summary>
    [Key(1)]
    public int MaxBlockSize
    {
        get
        {
            return this.maxBlockSize;
        }

        set
        {
            this.maxBlockSize = value;
            var info = NetHelper.CalculateGene(this.maxBlockSize);
            this.MaxBlockGenes = info.NumberOfGenes;
        }
    }

    /// <summary>
    /// Gets or sets the maximum stream length in bytes; negative values remove the length limit.
    /// </summary>
    /// <remarks>Zero permits only empty streams. Individual requests must declare a nonnegative length.</remarks>
    [Key(2)]
    public long MaxStreamLength
    {
        get
        {
            return this.maxStreamLength;
        }

        set
        {
            this.maxStreamLength = value;
            // this.MaxStreamGenes = info.NumberOfGenes;
        }
    }

    /// <summary>
    /// Gets or sets the stream window size in bytes, rounded to packet capacity.
    /// </summary>
    [Key(3)]
    public int StreamBufferSize
    {
        get
        {
            return this.streamBufferSize;
        }

        set
        {
            this.streamBufferSize = value;
            var info = NetHelper.CalculateGene(this.streamBufferSize);
            this.StreamBufferGenes = info.NumberOfGenes;
        }
    }

    /// <summary>
    /// Gets or sets a value indicating whether the server may call services of the client. It is set on both sides when <see cref="INetServiceWithConnectBidirectionally.ConnectBidirectionally"/> succeeds.
    /// </summary>
    /// <remarks>The library does not enforce this value. The client decides with <see cref="ClientConnection.PrepareBidirectionalConnection"/> and by enabling services for the returned connection.</remarks>
    [Key(4)]
    public bool EnableBidirectionalConnection { get; set; }

    /// <summary>
    /// Gets or sets how long an idle connection is kept open, in microseconds. The default is 5 seconds.
    /// </summary>
    /// <remarks>A connection stays open at least as long as a request may be in progress, so a longer <see cref="TransmissionTimeout"/> also extends this period.</remarks>
    [Key(5)]
    public long MinimumConnectionRetentionMics { get; set; }

    /// <summary>
    /// Gets or sets how long an operation waits for a transmission, an acknowledgement, or a response. The default is 4 seconds. It must be positive, and at most 24 days.
    /// </summary>
    /// <remarks>Increase it when a service method needs more time to respond. A request, response, or stream without any progress for the longer of 5 seconds and this value plus 1 second is released.</remarks>
    [Key(6)]
    public TimeSpan TransmissionTimeout { get; set; }

    /// <summary>
    /// Gets the number of packets required for <see cref="MaxBlockSize"/>.
    /// </summary>
    [IgnoreMember]
    public int MaxBlockGenes { get; private set; }

    /// <summary>
    /// Gets the number of packets that fit into <see cref="StreamBufferSize"/>.
    /// </summary>
    [IgnoreMember]
    public int StreamBufferGenes { get; private set; }

    private int maxBlockSize;
    private long maxStreamLength;
    private int streamBufferSize;

    /// <summary>
    /// Raises every limit of this agreement to the value of the target if the target is higher. No limit is lowered.
    /// </summary>
    /// <param name="target">The requested limits, or <see langword="null"/> to change nothing.</param>
    public void AcceptAll(ConnectionAgreement? target)
    {
        if (target is null)
        {
            return;
        }

        this.MaxTransmissions = Math.Max(this.MaxTransmissions, target.MaxTransmissions);
        this.MaxBlockSize = Math.Max(this.MaxBlockSize, target.MaxBlockSize);

        if (target.MaxStreamLength < 0)
        {// Any negative value removes the limit (see MaxStreamLength and IsInclusive).
            this.MaxStreamLength = -1;
        }
        else if (this.MaxStreamLength >= 0 && target.MaxStreamLength > this.MaxStreamLength)
        {
            this.MaxStreamLength = target.MaxStreamLength;
        }

        this.StreamBufferSize = Math.Max(this.StreamBufferSize, target.StreamBufferSize);
        this.EnableBidirectionalConnection |= target.EnableBidirectionalConnection;
        this.MinimumConnectionRetentionMics = Math.Max(this.MinimumConnectionRetentionMics, target.MinimumConnectionRetentionMics);
        this.TransmissionTimeout = this.TransmissionTimeout > target.TransmissionTimeout ? this.TransmissionTimeout : target.TransmissionTimeout;
    }

    /// <summary>
    /// Determines whether this agreement fits within the target's limits and capabilities.<br/>
    /// Returns <see langword="true"/> if it is within the range.
    /// </summary>
    /// <param name="target">The limits and capabilities to compare against.</param>
    /// <returns>True if the target permits this agreement; otherwise, false.</returns>
    public bool IsInclusive(ConnectionAgreement target)
    {
        if (this.MaxTransmissions > target.MaxTransmissions)
        {
            return false;
        }
        else if (this.MaxBlockSize > target.MaxBlockSize)
        {
            return false;
        }
        else if (target.MaxStreamLength >= 0)
        {
            if (this.MaxStreamLength < 0)
            {
                return false;
            }
            else if (this.MaxStreamLength > target.MaxStreamLength)
            {
                return false;
            }
        }

        if (this.StreamBufferSize > target.StreamBufferSize)
        {
            return false;
        }
        else if (this.EnableBidirectionalConnection && !target.EnableBidirectionalConnection)
        {
            return false;
        }
        else if (this.MinimumConnectionRetentionMics > target.MinimumConnectionRetentionMics)
        {
            return false;
        }
        else if (this.TransmissionTimeout > target.TransmissionTimeout)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Determines whether a stream of the declared length is permitted.
    /// </summary>
    /// <param name="maxStreamLength">The declared maximum length in bytes.</param>
    /// <returns><see langword="true"/> if the length is not negative and does not exceed <see cref="MaxStreamLength"/>.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool CheckStreamLength(long maxStreamLength)
    {
        if (maxStreamLength < 0)
        {
            return false;
        }

        if (this.maxStreamLength < 0)
        {
            return true;
        }

        return this.maxStreamLength >= maxStreamLength;
    }

    /// <summary>
    /// Determines whether a connection can work with these values.
    /// </summary>
    /// <returns><see langword="true"/> if requests are possible.</returns>
    internal bool IsValid()
        => this.MaxTransmissions > 0 &&
        this.MaxBlockSize >= 0 &&
        this.StreamBufferSize >= 0 &&
        this.TransmissionTimeout > TimeSpan.Zero &&
        this.TransmissionTimeout <= MaxTransmissionTimeout;
}
