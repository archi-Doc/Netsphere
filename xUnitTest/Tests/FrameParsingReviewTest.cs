// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Net;
using System.Reflection;
using Arc.Collections;
using Netsphere;
using Netsphere.Core;
using Netsphere.Packet;
using Xunit;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// Truncated and inconsistent frames of a connected peer are ignored: nothing is acknowledged, created, or kept.<br/>
/// A following gene of an unknown transmission is different on a server: its first gene may still arrive, so it is kept for a while.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class FrameParsingReviewTest
{
    private const uint TransmissionId = 77;

    private readonly NetFixture fixture;

    public FrameParsingReviewTest(NetFixture fixture) => this.fixture = fixture;

    public enum Frame
    {
        ShortFirstGene,
        FirstGeneWithShortPayload,
        FirstGeneWithLongPayload,
        UnknownTransmissionMode,
        InvalidDataControl,
        StreamBeyondTheAgreement,
        ShortFollowingGene,
        FollowingGeneAtPositionZero,
        FollowingGeneAtNegativePosition,
        FollowingGeneOfUnknownTransmission,
        ShortKnock,
        KnockOfUnknownTransmission,
        ShortKnockResponse,
    }

    public static TheoryData<Frame> Frames
        => new(Enum.GetValues<Frame>());

    [Fact]
    public void TruncatedAckEntriesAreIgnored()
    {
        using var connection = this.CreateConnection();
        var first = this.SendBlock(connection);
        var second = this.SendBlock(connection);
        var genes = first.GeneSerialMax;
        Assert.True(genes > 3);

        // The entry ends before the successive position and the number of ranges.
        Receive(connection, [.. Entry(genes, first.TransmissionId), 1, 2, 3, 4]);
        Assert.Equal(genes, Count(first));

        // The entry announces two ranges and holds one.
        Receive(connection, [.. Entry(genes, first.TransmissionId), .. BitConverter.GetBytes(0), .. BitConverter.GetBytes((ushort)2), .. BitConverter.GetBytes(0), .. BitConverter.GetBytes(genes)]);
        Assert.Equal(genes, Count(first));

        // A complete entry is processed, although the next one is cut off.
        Receive(connection, [.. Entry(genes, first.TransmissionId), .. BitConverter.GetBytes(genes), .. BitConverter.GetBytes((ushort)0), .. Entry(genes, second.TransmissionId), 1, 2]);
        Assert.True(first.IsDisposed);
        Assert.Equal(genes, Count(second));
        Assert.False(second.IsDisposed);
        Assert.Equal(1, connection.SendTransmissionsCount);

        static byte[] Entry(int maxReceivePosition, uint transmissionId)
            => [.. BitConverter.GetBytes(maxReceivePosition), .. BitConverter.GetBytes(transmissionId)];

        static void Receive(ClientConnection connection, byte[] frame)
        {
            var memory = BytePool.Default.Rent(frame.Length).AsMemory(0, frame.Length);
            try
            {
                frame.CopyTo(memory.Span);
                connection.ProcessReceive_Ack(memory);
                Assert.Equal(1, memory.Owner!.ReferenceCount);
            }
            finally
            {
                memory.Return();
            }
        }

        static int Count(SendTransmission transmission)
            => ((SendGene.GoshujinClass)typeof(SendTransmission).GetField("genes", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(transmission)!).GeneSerialListChain.Count;
    }

    [Theory]
    [MemberData(nameof(Frames))]
    public void MalformedFramesAreIgnoredByTheServer(Frame frame)
    {
        using var client = this.CreateConnection();
        using var server = new ServerConnection(client);
        if (frame == Frame.FollowingGeneOfUnknownTransmission)
        {// Not malformed for a server: the first gene, which creates the transmission, may have been overtaken by this one.
         // The gene waits for it and keeps the frame rented meanwhile. Nothing is created or acknowledged, and nothing leaks.
            var packet = CreateFollowingGene(TransmissionId + 1, 1);
            try
            {
                server.ProcessReceive_FollowingGene(packet);
                Assert.Equal(1, GetEarlyGeneCount(server));
                Assert.Equal(2, packet.Owner!.ReferenceCount);

                // The clean-up releases the gene when it has waited for 2 seconds, and not after 1 second.
                ElapseEarlyGenes(server, 1_000_000);
                server.CleanTransmission();
                Assert.Equal(1, GetEarlyGeneCount(server));
                Assert.Equal(2, packet.Owner.ReferenceCount);
                ElapseEarlyGenes(server, 1_000_001);
                server.CleanTransmission();
                Assert.Equal(0, GetEarlyGeneCount(server));
                Assert.Equal(1, packet.Owner.ReferenceCount);

                // Closing the connection releases a gene that still waits.
                server.ProcessReceive_FollowingGene(packet);
                Assert.Equal(1, GetEarlyGeneCount(server));
                Assert.Equal(2, packet.Owner.ReferenceCount);
                server.Dispose();
                Assert.Equal(0, GetEarlyGeneCount(server));
                Assert.Equal(1, packet.Owner.ReferenceCount);
            }
            finally
            {
                packet.Return();
            }
        }
        else
        {
            this.Receive(server, frame);
        }

        Assert.Equal(0, server.ReceiveTransmissionsCount);
        Assert.Null(server.AckQueue);
    }

    [Theory]
    [MemberData(nameof(Frames))]
    public void MalformedFramesAreIgnoredByTheClient(Frame frame)
    {
        using var client = this.CreateConnection();
        using var receiver = client.TryCreateReceiveTransmission(TransmissionId, null);
        Assert.NotNull(receiver);
        this.Receive(client, frame);
        Assert.Equal(NetTransmissionMode.Initial, receiver.Mode); // The receiver still waits for a valid first gene.
        Assert.Equal(1, client.ReceiveTransmissionsCount);
        Assert.Null(client.AckQueue);
    }

    [Fact]
    public void AFirstGeneOfAnUnknownTransmissionIsIgnoredByTheClient()
    {// A client receives only the responses to its own requests.
        using var client = this.CreateConnection();
        var packet = CreateFirstGene(0, TransmissionId, DataControl.Valid, 1, 16);
        try
        {
            client.ProcessReceive_FirstGene(packet);
            Assert.Equal(0, client.ReceiveTransmissionsCount);
            Assert.Equal(1, packet.Owner!.ReferenceCount);
        }
        finally
        {
            packet.Return();
        }
    }

    [Fact]
    public async Task ShortProtectedPacketsDoNotReopenAConnection()
    {
        var netTerminal = this.fixture.NetUnit.NetTerminal;
        using var client = await netTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(client);
        var server = client.PrepareBidirectionalConnection();
        server.ChangeStateInternal(Connection.State.Closed);

        // The header only (the obsolete close packet), and a header with a part of the nonce. Neither is authenticated.
        foreach (var length in new[] { PacketHeader.Length, PacketHeader.Length + 4, })
        {
            var packet = PacketPool.Rent().AsMemory(0, length);
            try
            {
                packet.Span.Clear();
                BitConverter.TryWriteBytes(packet.Span.Slice(8), (ushort)PacketType.Protected);
                BitConverter.TryWriteBytes(packet.Span.Slice(10), client.ConnectionId);
                netTerminal.ConnectionTerminal.ProcessReceive(server.DestinationEndpoint, false, (ushort)PacketType.Protected, packet);
                Assert.True(server.IsClosed);
            }
            finally
            {
                packet.Return();
            }
        }

        // An authenticated packet that is too short for a frame type.
        Assert.True(client.CreatePacket(new byte[1], out var authenticated));
        try
        {
            netTerminal.ConnectionTerminal.ProcessReceive(server.DestinationEndpoint, false, (ushort)PacketType.Protected, authenticated);
            Assert.True(server.IsClosed);
        }
        finally
        {
            authenticated.Return();
        }
    }

    private static BytePool.RentedMemory CreateFirstGene(ushort transmissionMode, uint transmissionId, DataControl dataControl, long totalGeneOrStreamLength, int payloadLength, int length = -1)
    {// The frame without its type, as the connection passes it on.
        var packet = BytePool.Default.Rent(FirstGeneFrame.LengthExcludingFrameType + payloadLength).AsMemory(0, length >= 0 ? length : FirstGeneFrame.LengthExcludingFrameType + payloadLength);
        packet.Owner!.Array.AsSpan().Clear();
        var span = packet.Owner.Array.AsSpan();
        BitConverter.TryWriteBytes(span, transmissionMode);
        BitConverter.TryWriteBytes(span.Slice(2), transmissionId);
        BitConverter.TryWriteBytes(span.Slice(6), (ushort)dataControl);
        if (transmissionMode == 1)
        {
            BitConverter.TryWriteBytes(span.Slice(12), totalGeneOrStreamLength);
        }
        else
        {
            BitConverter.TryWriteBytes(span.Slice(12), (int)totalGeneOrStreamLength);
        }

        return packet;
    }

    private static BytePool.RentedMemory CreateFollowingGene(uint transmissionId, int position, int length = FollowingGeneFrame.LengthExcludingFrameType + 16)
    {
        var packet = BytePool.Default.Rent(Math.Max(length, FollowingGeneFrame.LengthExcludingFrameType)).AsMemory(0, length);
        var span = packet.Owner!.Array.AsSpan();
        span.Clear();
        BitConverter.TryWriteBytes(span, transmissionId);
        BitConverter.TryWriteBytes(span.Slice(4), (ushort)DataControl.Valid);
        BitConverter.TryWriteBytes(span.Slice(6), position);
        return packet;
    }

    private static BytePool.RentedMemory CreateKnock(uint transmissionId, int length)
    {
        var packet = BytePool.Default.Rent(8).AsMemory(0, length);
        var span = packet.Owner!.Array.AsSpan();
        span.Clear();
        BitConverter.TryWriteBytes(span, transmissionId);
        BitConverter.TryWriteBytes(span.Slice(4), 100);
        return packet;
    }

    private static int GetEarlyGeneCount(Connection connection)
        => (int)typeof(Connection).GetField("earlyGeneCount", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connection)!;

    private static void ElapseEarlyGenes(Connection connection, long mics)
    {// Moves the arrival of the genes that wait for their first gene into the past.
        var genes = (Array)typeof(Connection).GetField("earlyGenes", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connection)!;
        for (var i = 0; i < genes.Length; i++)
        {
            var gene = genes.GetValue(i)!; // A copy of the structure.
            var field = gene.GetType().GetField("ReceivedMics")!;
            field.SetValue(gene, (long)field.GetValue(gene)! - mics);
            genes.SetValue(gene, i);
        }
    }

    private void Receive(Connection connection, Frame frame)
    {
        var endpoint = connection.DestinationEndpoint;
        BytePool.RentedMemory packet;
        switch (frame)
        {
            case Frame.ShortFirstGene:
                packet = CreateFirstGene(0, TransmissionId, DataControl.Valid, 1, 16, FirstGeneFrame.LengthExcludingFrameType - 1);
                connection.ProcessReceive_FirstGene(packet);
                break;

            case Frame.FirstGeneWithShortPayload:
                // The first gene of several is always full.
                packet = CreateFirstGene(0, TransmissionId, DataControl.Valid, 2, 16);
                connection.ProcessReceive_FirstGene(packet);
                break;

            case Frame.FirstGeneWithLongPayload:
                packet = CreateFirstGene(0, TransmissionId, DataControl.Valid, 1, FirstGeneFrame.MaxGeneLength + 1);
                connection.ProcessReceive_FirstGene(packet);
                break;

            case Frame.UnknownTransmissionMode:
                packet = CreateFirstGene(2, TransmissionId, DataControl.Valid, 1, 16);
                connection.ProcessReceive_FirstGene(packet);
                break;

            case Frame.InvalidDataControl:
                packet = CreateFirstGene(0, TransmissionId, DataControl.Initial, 1, 16);
                connection.ProcessReceive_FirstGene(packet);
                break;

            case Frame.StreamBeyondTheAgreement:
                packet = CreateFirstGene(1, TransmissionId, DataControl.Valid, connection.Agreement.MaxStreamLength + 1, 16);
                connection.ProcessReceive_FirstGene(packet);
                break;

            case Frame.ShortFollowingGene:
                packet = CreateFollowingGene(TransmissionId, 1, FollowingGeneFrame.LengthExcludingFrameType - 1);
                connection.ProcessReceive_FollowingGene(packet);
                break;

            case Frame.FollowingGeneAtPositionZero:
                packet = CreateFollowingGene(TransmissionId, 0);
                connection.ProcessReceive_FollowingGene(packet);
                break;

            case Frame.FollowingGeneAtNegativePosition:
                packet = CreateFollowingGene(TransmissionId, -1);
                connection.ProcessReceive_FollowingGene(packet);
                break;

            case Frame.FollowingGeneOfUnknownTransmission:
                packet = CreateFollowingGene(TransmissionId + 1, 1);
                connection.ProcessReceive_FollowingGene(packet);
                break;

            case Frame.ShortKnock:
                packet = CreateKnock(TransmissionId, KnockFrame.Length - 3);
                connection.ProcessReceive_Knock(packet);
                break;

            case Frame.KnockOfUnknownTransmission:
                packet = CreateKnock(TransmissionId + 1, KnockFrame.Length - 2);
                connection.ProcessReceive_Knock(packet);
                break;

            default:
                packet = CreateKnock(TransmissionId, KnockResponseFrame.Length - 3);
                connection.ProcessReceive_KnockResponse(packet);
                break;
        }

        Assert.Equal(1, packet.Owner!.ReferenceCount); // Nothing kept the frame.
        packet.Return();
    }

    private ClientConnection CreateConnection()
    {// No thread sends the acknowledgements and genes of this terminal.
        var terminal = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, this.fixture.NetUnit.NetTerminal);
        var connection = new ClientConnection(this.fixture.NetUnit.NetTerminal.PacketTerminal, terminal, 12345, Alternative.NetNode, new(0, new IPEndPoint(IPAddress.Loopback, 12345)));
        connection.Initialize(new ConnectionAgreement() { MaxStreamLength = 1_000_000, }, new byte[Connection.EmbryoSize]);
        return connection;
    }

    private SendTransmission SendBlock(ClientConnection connection)
    {
        var transmission = connection.TryCreateSendTransmission();
        Assert.NotNull(transmission);
        var memory = BytePool.Default.Rent(10_000).AsMemory(0, 10_000);
        try
        {
            Assert.Equal(NetResult.Success, transmission.SendBlock(0, 0, memory, null));
        }
        finally
        {
            memory.Return();
        }

        return transmission;
    }
}
