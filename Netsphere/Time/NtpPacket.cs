// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Misc;

/// <summary>
/// Encodes and decodes an NTP packet and calculates clock offset and round-trip time.
/// </summary>
public class NtpPacket
{
    private const long CompensatingRate32 = 0x100000000L;
    private const double CompensatingRate16 = 65536d;
    private static readonly DateTime CompensatingDateTime = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime PassedCompensatingDateTime = CompensatingDateTime.AddSeconds(CompensatingRate32);

    /// <summary>
    /// Gets the serialized packet.
    /// </summary>
    public byte[] PacketData { get; private set; }

    /// <summary>
    /// Gets the time at which this instance was created. For a response, this is the time of its arrival.
    /// </summary>
    public DateTime PacketCreatedTime { get; private set; }

    /// <summary>
    /// Creates a request with the current time.
    /// </summary>
    /// <returns>The request.</returns>
    public static NtpPacket CreateSendPacket()
    {
        var packet = new byte[48];
        var time = BitConverter.GetBytes(IPAddress.HostToNetworkOrder(DateTimeToNtpTimeStamp(Time.GetFixedUtcNow())));

        packet[0] = 0x1B;
        Array.Copy(time, 0, packet, 40, 8);
        return new NtpPacket(packet);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="NtpPacket"/> class.
    /// </summary>
    /// <param name="packetData">The serialized packet, at least 48 bytes.</param>
    public NtpPacket(byte[] packetData)
    {
        ArgumentNullException.ThrowIfNull(packetData);
        if (packetData.Length < 48)
        {
            throw new ArgumentException("An NTP packet must contain at least 48 bytes.", nameof(packetData));
        }

        this.PacketData = packetData;
        this.PacketCreatedTime = Time.GetFixedUtcNow();
    }

    internal bool IsResponseTo(NtpPacket request)
    {// An unsynchronized server, or a kiss-o'-death packet (stratum 0), does not carry a usable time.
        return this.Mode == 4 && // Server
            this.LeapIndicator != 3 &&
            this.Stratum is > 0 and < 16 &&
            this.PacketData.AsSpan(24, 8).SequenceEqual(request.PacketData.AsSpan(40, 8)) && // The originate timestamp is the transmit timestamp of the request.
            this.PacketData.AsSpan(40, 8).ContainsAnyExcept((byte)0);
    }

    private static DateTime GetCompensatingDatetime(uint seconds)
        => (seconds & 0x80000000) == 0 ? PassedCompensatingDateTime : CompensatingDateTime;

    private static DateTime GetCompensatingDatetime(DateTime dateTime)
        => dateTime >= PassedCompensatingDateTime ? PassedCompensatingDateTime : CompensatingDateTime;

    private static double SignedFixedPointToDouble(int signedFixedPoint)
        => signedFixedPoint / CompensatingRate16;

    private static DateTime NtpTimeStampToDateTime(long ntpTimeStamp)
    {
        var seconds = (uint)(ntpTimeStamp >> 32);
        var secondsFraction = (uint)(ntpTimeStamp & uint.MaxValue);
        var milliseconds = ((long)seconds * 1000) + ((long)secondsFraction * 1000 / CompensatingRate32);
        return GetCompensatingDatetime(seconds) + TimeSpan.FromMilliseconds(milliseconds);
    }

    private static long DateTimeToNtpTimeStamp(DateTime dateTime)
    {
        var compensatingDatetime = GetCompensatingDatetime(dateTime);
        var ntpStandardTick = (dateTime - compensatingDatetime).TotalMilliseconds;

        var seconds = (uint)(dateTime - compensatingDatetime).TotalSeconds;
        var secondsFraction = (uint)((ntpStandardTick % 1000) * CompensatingRate32 / 1000);
        return (long)(((ulong)seconds << 32) | secondsFraction);
    }

    /// <summary>
    /// Gets the leap indicator. The value 3 means that the server is not synchronized.
    /// </summary>
    public int LeapIndicator
        => (this.PacketData[0] >> 6) & 0x03;

    /// <summary>
    /// Gets the version of the protocol.
    /// </summary>
    public int Version
        => (this.PacketData[0] >> 3) & 0x07;

    /// <summary>
    /// Gets the mode: 3 for a request, 4 for a response.
    /// </summary>
    public int Mode
        => this.PacketData[0] & 0x07;

    /// <summary>
    /// Gets the distance of the server from its reference clock. Zero means that the time is not valid.
    /// </summary>
    public int Stratum
        => this.PacketData[1];

    /// <summary>
    /// Gets the polling interval in seconds.
    /// </summary>
    public int PollInterval => (sbyte)this.PacketData[2] switch
    {
        0 => 1,
        1 => 2,
        var interval => (int)Math.Pow(2, interval),
    };

    /// <summary>
    /// Gets the precision of the clock in seconds.
    /// </summary>
    public double Precision
        => Math.Pow(2, (sbyte)this.PacketData[3]);

    /// <summary>
    /// Gets the round-trip time to the reference clock in seconds.
    /// </summary>
    public double RootDelay
    => SignedFixedPointToDouble(IPAddress.NetworkToHostOrder(BitConverter.ToInt32(this.PacketData, 4)));

    /// <summary>
    /// Gets the maximum error to the reference clock in seconds.
    /// </summary>
    public double RootDispersion
    => (uint)IPAddress.NetworkToHostOrder(BitConverter.ToInt32(this.PacketData, 8)) / CompensatingRate16;

    /// <summary>
    /// Gets the time at which the clock of the server was last corrected.
    /// </summary>
    public DateTime ReferenceTimestamp
        => NtpTimeStampToDateTime(IPAddress.NetworkToHostOrder(BitConverter.ToInt64(this.PacketData, 16)));

    /// <summary>
    /// Gets the time at which the request was sent, according to the client.
    /// </summary>
    public DateTime OriginateTimestamp // t0
        => NtpTimeStampToDateTime(IPAddress.NetworkToHostOrder(BitConverter.ToInt64(this.PacketData, 24)));

    /// <summary>
    /// Gets the time at which the request arrived, according to the server.
    /// </summary>
    public DateTime ReceiveTimestamp // t1
        => NtpTimeStampToDateTime(IPAddress.NetworkToHostOrder(BitConverter.ToInt64(this.PacketData, 32)));

    /// <summary>
    /// Gets the time at which the packet was sent, according to its sender.
    /// </summary>
    public DateTime TransmitTimestamp // t2
        => NtpTimeStampToDateTime(IPAddress.NetworkToHostOrder(BitConverter.ToInt64(this.PacketData, 40)));

    /// <summary>
    /// Gets the difference to add to the clock of this computer.
    /// </summary>
    public TimeSpan TimeOffset // ((t1 - t0) + (t2 - t3)) / 2
        => new TimeSpan((this.ReceiveTimestamp - this.OriginateTimestamp + (this.TransmitTimestamp - this.PacketCreatedTime)).Ticks / 2);

    /// <summary>
    /// Gets the round-trip time without the processing time of the server.
    /// </summary>
    public TimeSpan RoundtripTime // t3 - t0 - (t2 - t1)
        => this.PacketCreatedTime - this.OriginateTimestamp - (this.TransmitTimestamp - this.ReceiveTimestamp);

    /// <summary>
    /// Gets the current time according to the server (UTC).
    /// </summary>
    public DateTime CorrectedUtcNow => Time.GetFixedUtcNow() + this.TimeOffset;
}
