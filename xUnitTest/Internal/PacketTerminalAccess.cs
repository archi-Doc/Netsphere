// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Collections;
using System.Net;
using System.Reflection;
using Arc.Collections;
using Arc.Threading;
using Netsphere.Core;
using Netsphere.Packet;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// Reads the queues of a <see cref="PacketTerminal"/> that no thread processes.
/// </summary>
internal static class PacketTerminalAccess
{
    public readonly record struct Packet(IPEndPoint EndPoint, BytePool.RentedMemory MemoryOwner, object? Request);

    /// <summary>
    /// Gets the requests, which wait for a response, then the frames of the connections, then the replies to other nodes.
    /// </summary>
    /// <param name="terminal">The terminal.</param>
    /// <returns>The packets. They still belong to the terminal.</returns>
    public static Packet[] GetPackets(PacketTerminal terminal)
    {
        var items = GetField<object>(terminal, "items");
        var lockObject = (SemaphoreLock)items.GetType().GetProperty("LockObject")!.GetValue(items)!;
        using (lockObject.EnterScope())
        {
            var packets = new List<Packet>();
            foreach (var x in (IEnumerable)items)
            {
                packets.Add(new((IPEndPoint)x.GetType().GetProperty("EndPoint")!.GetValue(x)!, (BytePool.RentedMemory)x.GetType().GetProperty("MemoryOwner")!.GetValue(x)!, x));
            }

            packets.AddRange(GetField<Queue<NetSender.Item>>(terminal, "frames").Select(x => new Packet(x.EndPoint, x.MemoryOwner, null)));
            packets.AddRange(GetField<Queue<NetSender.Item>>(terminal, "replies").Select(x => new Packet(x.EndPoint, x.MemoryOwner, null)));
            return packets.ToArray();
        }
    }

    private static T GetField<T>(object instance, string name)
        => (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;
}
