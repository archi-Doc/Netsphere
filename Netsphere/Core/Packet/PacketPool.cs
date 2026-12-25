// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere;

internal static class PacketPool
{
    public const int MaxPacketSize = 2048;
    public const int PoolLimit = 4_096; // Covers the largest default block (4 MB = 3,361 packets), which a sender and a receiver hold at once.

    static PacketPool()
    {
        packetPool = BytePool.CreateFlat(MaxPacketSize, 2); // Only the bucket of the packets is used.
        packetPool.SetPoolLimit(MaxPacketSize, PoolLimit); // Not thread-safe; the pool is not shared yet.
    }

    public static BytePool.RentedArray Rent() => packetPool.Rent(MaxPacketSize);

    private static BytePool packetPool;
}
