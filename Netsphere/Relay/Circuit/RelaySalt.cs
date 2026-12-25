// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Relay;

/// <summary>
/// Creates the salts of the packets that a node sends through a relay circuit.
/// </summary>
/// <remarks>
/// The salt in the relay header is the only part of the nonces of both relay encryption layers that changes from packet to packet,
/// so two packets that are encrypted with the keys of a circuit must not have the same salt. A random salt of 32 bits repeats by chance after some ten thousand packets.<br/>
/// A counter does not repeat for 2^31 packets. Both directions use the same keys: the owner of the circuit sends salts with the highest bit clear,
/// and a relay sets this bit in the salts that it creates (<see cref="RelayExchange.NewSalt"/>).<br/>
/// The receivers do not check the salt, so the wire format is the same as with random salts. Three cases remain: a node of an earlier version creates random salts,
/// a circuit or an exchange that carries more than 2^31 packets in one direction starts its salts again,
/// and in a circuit of several relays the few responses that an inner relay wraps use the counter of that relay instead of the one of the outermost relay.
/// Excluding them needs a longer nonce in the relay header, or a key for each direction with a packet number, and both change the wire format.
/// </remarks>
internal sealed class RelaySalt
{
    /// <summary>
    /// The bits of the counter.
    /// </summary>
    public const uint ValueMask = 0x7FFF_FFFF;

    /// <summary>
    /// The bit that marks a salt created by a relay.
    /// </summary>
    public const uint RelayBit = 0x8000_0000;

    private uint value = RandomVault.Default.NextUInt32(); // A random start, so that a salt does not tell how many packets the node has sent.

    /// <summary>
    /// Gets the salt of the next packet. Several threads send packets, so the counter is advanced atomically.
    /// </summary>
    /// <returns>The salt, with the highest bit clear.</returns>
    public uint Next()
        => Interlocked.Increment(ref this.value) & ValueMask;
}
