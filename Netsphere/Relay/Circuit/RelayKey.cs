// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Runtime.InteropServices;
using Netsphere.Packet;

namespace Netsphere.Relay;

/// <summary>
/// Stores a published snapshot of relay endpoints and encryption keys.
/// </summary>
internal class RelayKey
{
    public RelayKey()
    {
        this.salt = new();
    }

    public RelayKey(RelayNode.GoshujinClass relayNodes, RelaySalt? salt = null)
    {// using (relayNodes.LockObject.EnterScope())
        // salt: the counter of the circuit. A relay that stays in the circuit keeps its keys in the next snapshot, so the snapshots of a circuit must not count separately.
        this.salt = salt ?? new();
        this.NumberOfRelays = relayNodes.Count;
        var node = relayNodes.LinkedListChain.First;
        if (node is not null)
        {
            this.FirstEndpoint = node.Endpoint;
            this.FirstKeyAndNonce = node.InnerKeyAndNonce;

            this.EmbryoKeyArray = new byte[relayNodes.Count][];
            this.EmbryoSaltArray = new ulong[relayNodes.Count];
            this.EmbryoSecretArray = new ulong[relayNodes.Count];
            for (var i = 0; node is not null; i++)
            {
                this.EmbryoKeyArray[i] = new byte[Aegis256.KeySize];
                node.ClientConnection.EmbryoKey.CopyTo(this.EmbryoKeyArray[i]);
                this.EmbryoSaltArray[i] = node.ClientConnection.EmbryoSalt;
                this.EmbryoSecretArray[i] = node.ClientConnection.EmbryoSecret;

                node = node.LinkedListLink.Next;
            }
        }
    }

    public int NumberOfRelays { get; }

    public NetEndpoint FirstEndpoint { get; }

    public byte[] FirstKeyAndNonce { get; } = [];

    public byte[][] EmbryoKeyArray { get; } = [];

    public ulong[] EmbryoSaltArray { get; } = [];

    public ulong[] EmbryoSecretArray { get; } = [];

    /// <summary>
    /// Gets when a packet was last received through the circuit, or zero.
    /// </summary>
    public long LastReceivedMics => Volatile.Read(ref this.lastReceivedMics);

    private readonly RelaySalt salt; // Shared with the other snapshots of the circuit.
    private long lastReceivedMics; // The receiving threads write it, and RelayCircuit.Clean() reads it.

    /// <summary>
    /// Records that the first relay has just delivered an authentic packet, which shows that the circuit is in use and alive.
    /// </summary>
    public void SetReceived()
    {
        var mics = Mics.FastSystem;
        if (Volatile.Read(ref this.lastReceivedMics) != mics)
        {// Written once per tick of the cached clock, not per packet: the senders read this object for every packet.
            Volatile.Write(ref this.lastReceivedMics, mics);
        }
    }

    public bool TryDecrypt(NetEndpoint endpoint, ref BytePool.RentedMemory rentMemory, out NetAddress originalAddress, out int relayNumber)
    {
        relayNumber = 0;
        if (rentMemory.Owner is null || !endpoint.Equals(this.FirstEndpoint))
        {
            originalAddress = default;
            return false;
        }

        // Decrypt (RelayTagCode)
        if (!RelayHelper.TryDecrypt(this.FirstKeyAndNonce, ref rentMemory, out _))
        {
            goto Exit;
        }

        var span = rentMemory.Span;
        if (span.Length < (RelayHeader.RelayIdLength + RelayHeader.Length))
        {
            goto Exit;
        }

        span = span.Slice(RelayHeader.RelayIdLength);
        var salt4 = MemoryMarshal.Read<uint>(span);
        var encryptedSpan = span.Slice(RelayHeader.PlainLength);
        Span<byte> nonce32 = stackalloc byte[32];

        for (var i = 0; i < this.NumberOfRelays; i++)
        {
            RelayHelper.CreateNonce(salt4, this.EmbryoSaltArray[i], this.EmbryoSecretArray[i], nonce32);
            Aegis256.TryDecrypt(encryptedSpan, encryptedSpan, nonce32, this.EmbryoKeyArray[i], default, 0);

            var relayHeader = MemoryMarshal.Read<RelayHeader>(span);
            if (relayHeader.Zero == 0)
            {// Decrypted
                var span2 = rentMemory.Span;
                MemoryMarshal.Write(span2, relayHeader.NetAddress.RelayId);
                span2 = span2.Slice(sizeof(RelayId));
                MemoryMarshal.Write(span2, (RelayId)0);
                span2 = span2.Slice(sizeof(RelayId));

                span = span.Slice(RelayHeader.Length);
                span.CopyTo(span2);
                rentMemory = rentMemory.Slice(0, RelayHeader.RelayIdLength + span.Length);

                originalAddress = relayHeader.NetAddress;
                relayNumber = i + 1;
                this.SetReceived();
                return true;
            }
        }

Exit:
        originalAddress = default;
        return false;
    }

    public bool TryEncrypt(int relayNumber, NetAddress destination, ReadOnlySpan<byte> content, out BytePool.RentedMemory encrypted, out NetEndpoint relayEndpoint)
    {
        encrypted = default;
        if (content.Length < PacketHeader.Length ||
            content.Length > NetConstants.MaxPacketLength - RelayHeader.Length - Aegis128L.MinTagSize)
        {
            goto Error;
        }

        // PacketHeaderCode
        content = content.Slice(RelayHeader.RelayIdLength); // Skip relay id

        if (relayNumber < 0)
        {// The target relay
            if (this.NumberOfRelays < -(long)relayNumber)
            {
                goto Error;
            }

            relayNumber = -relayNumber;
            destination = NetAddress.Relay;
        }
        else if (relayNumber > 0)
        {// The minimum number of relays
            if (this.NumberOfRelays < relayNumber)
            {
                goto Error;
            }

            relayNumber = this.NumberOfRelays;
        }
        else
        {// No relay
            goto Error;
        }

        encrypted = PacketPool.Rent().AsMemory();

        // RelayId
        var span = encrypted.Span;
        BitConverter.TryWriteBytes(span, (RelayId)0); // SourceRelayId
        span = span.Slice(sizeof(RelayId));
        BitConverter.TryWriteBytes(span, this.FirstEndpoint.RelayId); // DestinationRelayId
        span = span.Slice(sizeof(RelayId));

        // RelayHeader
        var relayHeader = new RelayHeader(this.salt.Next(), destination); // A counter: a random salt would repeat, and with it the nonces of both encryption layers (see RelaySalt).
        MemoryMarshal.Write(span, relayHeader);
        span = span.Slice(RelayHeader.Length);

        // Content
        content.CopyTo(span);

        var encryptionContent = encrypted.Span.Slice(RelayHeader.RelayIdLength + RelayHeader.PlainLength, RelayHeader.CipherLength + content.Length);
        Span<byte> nonce32 = stackalloc byte[32];
        try
        {
            for (var i = relayNumber - 1; i >= 0; i--)
            {
                RelayHelper.CreateNonce(relayHeader.Salt, this.EmbryoSaltArray[i], this.EmbryoSecretArray[i], nonce32);
                Aegis256.Encrypt(encryptionContent, encryptionContent, nonce32, this.EmbryoKeyArray[i], default, 0);
            }
        }
        catch
        {
            goto Error;
        }

        encrypted = encrypted.Slice(0, RelayHeader.RelayIdLength + RelayHeader.Length + content.Length);

        // Encrypt (RelayTagCode)
        RelayHelper.Encrypt(this.FirstKeyAndNonce, ref encrypted);

        Debug.Assert(encrypted.Memory.Length <= NetConstants.MaxPacketLength);
        relayEndpoint = this.FirstEndpoint;
        return true;

Error:
        encrypted.Return();
        encrypted = default;
        relayEndpoint = default;
        return false;
    }
}
