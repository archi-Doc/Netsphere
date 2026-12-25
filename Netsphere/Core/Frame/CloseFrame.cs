// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Packet;

#pragma warning disable CS0649

internal readonly struct CloseFrame
{// CloseFrameCode
    public const int Length = 10;

    public readonly FrameType FrameType; // 2 bytes
    public readonly uint LastCreatedId; // 4 bytes, ClosedRequests.Created of the sender. The versions up to 0.65.0 send neither of the ids, and ignore them.
    public readonly uint LastReceivedId; // 4 bytes, ClosedRequests.Received of the sender.
}
