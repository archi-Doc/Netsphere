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
/// Covers the records that a connection keeps of its transmissions: how long a completed receive transmission answers resent genes, and how transmission ids are assigned.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class TransmissionRecordAuditTest
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private static long lastDataId = 0x5452_4175_6469_7400;

    private readonly NetFixture fixture;

    public TransmissionRecordAuditTest(NetFixture fixture) => this.fixture = fixture;

    [Theory]
    [InlineData(4, 5_500)] // Default timeout: a callback request is resent for 5 seconds plus the cleaning interval.
    [InlineData(30, 5_500)]
    [InlineData(30, 31_000)]
    public void ResentRequestIsNotHandledAgainWhileTheClientMayResend(int timeoutSeconds, int ageMilliseconds)
    {
        var responder = this.RegisterResponder();
        using var client = this.CreateConnection(new() { TransmissionTimeout = TimeSpan.FromSeconds(timeoutSeconds) });
        using var server = new ServerConnection(client);
        try
        {
            ReceiveFirstGene(server, 7, 1, responder.DataId);
            Assert.Equal(1, responder.Count);
            Assert.Null(server.AckQueue); // Acknowledged at once.
            var record = FindRecord(server, 7);
            Assert.NotNull(record);
            Assert.True(record.IsDisposed);

            // The acknowledgements were lost, and the client resends the request until its own timeout.
            record.ReceivedOrDisposedMics = Mics.FastSystem - Mics.FromMilliseconds(ageMilliseconds);
            server.CleanTransmission();
            ReceiveFirstGene(server, 7, 1, responder.DataId);

            Assert.Equal(1, responder.Count);
            Assert.Same(record, FindRecord(server, 7));
            Assert.NotNull(server.AckQueue); // Acknowledged again.
        }
        finally
        {
            server.CloseAllTransmission();
        }
    }

    [Theory]
    [InlineData(4, 8)]
    [InlineData(30, 40)]
    public void RecordOfACompletedRequestIsReleasedWhenTheClientCanNoLongerResend(int timeoutSeconds, int ageSeconds)
    {
        var responder = this.RegisterResponder();
        using var client = this.CreateConnection(new() { TransmissionTimeout = TimeSpan.FromSeconds(timeoutSeconds) });
        using var server = new ServerConnection(client);
        try
        {
            ReceiveFirstGene(server, 7, 1, responder.DataId);
            var record = FindRecord(server, 7);
            Assert.NotNull(record);

            record.ReceivedOrDisposedMics = Mics.FastSystem - Mics.FromSeconds(ageSeconds);
            server.CleanTransmission();
            Assert.Null(FindRecord(server, 7));
            Assert.Empty(GetDisposedRecords(server));

            // The client does not resend anymore, so this is a copy of the datagram. The server still remembers the id, and does not handle the request again.
            ReceiveFirstGene(server, 7, 1, responder.DataId);
            Assert.Equal(1, responder.Count);
            Assert.Null(FindRecord(server, 7));
        }
        finally
        {
            server.CloseAllTransmission();
        }
    }

    [Fact]
    public void ManyRecordsAreKeptOnlyForAShortTime()
    {// The client may resend for an hour, but the records of an hour could fill the memory.
        const int Limit = 4_096;
        var responder = this.RegisterResponder();
        using var client = this.CreateConnection(new() { TransmissionTimeout = TimeSpan.FromHours(1) });
        using var server = new ServerConnection(client);
        try
        {
            for (var i = 1u; i <= Limit + 10; i++)
            {
                ReceiveFirstGene(server, i, 1, responder.DataId);
            }

            // Every record is recent.
            server.CleanTransmission();
            Assert.Equal(Limit + 10, GetDisposedRecords(server).Count);

            // The oldest records are released down to the limit.
            foreach (var x in GetDisposedRecords(server))
            {
                x.ReceivedOrDisposedMics -= Mics.FromSeconds(6);
            }

            server.CleanTransmission();
            Assert.Equal(Limit, GetDisposedRecords(server).Count);
            Assert.Null(FindRecord(server, 10));
            Assert.NotNull(FindRecord(server, 11));
        }
        finally
        {
            server.CloseAllTransmission();
        }
    }

    [Fact]
    public void ResentFirstGeneKeepsTheRecordOfACompletedRequest()
    {
        var responder = this.RegisterResponder();
        using var client = this.CreateConnection(new());
        using var server = new ServerConnection(client);
        try
        {
            ReceiveFirstGene(server, 7, 1, responder.DataId);
            ReceiveFirstGene(server, 8, 1, responder.DataId);
            Assert.Equal(2, responder.Count);
            var record = FindRecord(server, 7);
            var other = FindRecord(server, 8);
            Assert.NotNull(record);
            Assert.NotNull(other);
            Assert.Equal([record, other], GetDisposedRecords(server));

            var stale = Mics.FastSystem - Mics.FromSeconds(4);
            record.ReceivedOrDisposedMics = stale;
            other.ReceivedOrDisposedMics = stale;
            ReceiveFirstGene(server, 7, 1, responder.DataId);
            Assert.Equal(2, responder.Count);
            Assert.True(record.ReceivedOrDisposedMics > stale);

            // The cleanup stops at the first record that is still young, so the records stay ordered by time.
            Assert.Equal([other, record], GetDisposedRecords(server));

            // The client still resends 4 seconds later, 8 seconds after the request was completed.
            record.ReceivedOrDisposedMics -= Mics.FromSeconds(4);
            other.ReceivedOrDisposedMics -= Mics.FromSeconds(4);
            server.CleanTransmission();
            ReceiveFirstGene(server, 7, 1, responder.DataId);
            Assert.Equal(2, responder.Count);
            Assert.Same(record, FindRecord(server, 7));
            Assert.Null(FindRecord(server, 8)); // Nothing was resent for this one.
        }
        finally
        {
            server.CloseAllTransmission();
        }
    }

    [Fact]
    public void ResentFollowingGeneKeepsTheRecordOfACompletedRequest()
    {
        var responder = this.RegisterResponder();
        using var client = this.CreateConnection(new());
        using var server = new ServerConnection(client);
        try
        {
            ReceiveFirstGene(server, 7, 5, responder.DataId);
            for (var i = 1; i < 5; i++)
            {
                ReceiveFollowingGene(server, 7, i, i == 4 ? 1 : FollowingGeneFrame.MaxGeneLength);
            }

            Assert.Equal(1, responder.Count);
            var record = FindRecord(server, 7);
            Assert.NotNull(record);
            Assert.True(record.IsDisposed);

            var stale = Mics.FastSystem - Mics.FromSeconds(4);
            record.ReceivedOrDisposedMics = stale;
            ReceiveFollowingGene(server, 7, 2, FollowingGeneFrame.MaxGeneLength);
            Assert.True(record.ReceivedOrDisposedMics > stale);

            record.ReceivedOrDisposedMics -= Mics.FromSeconds(4);
            server.CleanTransmission();
            Assert.Same(record, FindRecord(server, 7));
            Assert.Equal(1, responder.Count);
        }
        finally
        {
            server.CloseAllTransmission();
        }
    }

    [Fact]
    public void ResentResponseKeepsTheRecordOfTheClient()
    {
        using var connection = this.CreateConnection(new());
        try
        {
            using var receiver = connection.TryCreateReceiveTransmission(7, null);
            Assert.NotNull(receiver);
            ReceiveFirstGene(connection, 7, 1, 0);
            Assert.Equal(NetResult.Success, receiver.Result);
            Assert.Null(connection.AckQueue);

            var stale = Mics.FastSystem - Mics.FromSeconds(4);
            receiver.ReceivedOrDisposedMics = stale;
            ReceiveFirstGene(connection, 7, 1, 0);
            Assert.NotNull(connection.AckQueue);
            Assert.True(receiver.ReceivedOrDisposedMics > stale);

            // The server still resends the response, because the acknowledgements were lost.
            receiver.ReceivedOrDisposedMics -= Mics.FromSeconds(3);
            connection.CleanTransmission();
            Assert.Same(receiver, FindRecord(connection, 7));
        }
        finally
        {
            connection.CloseAllTransmission();
        }
    }

    [Fact]
    public void ClientReleasesTheRecordOfAResponseAfterTheDisposalTime()
    {// A response that is received again is not handled again, so a client does not keep the record for the transmission timeout.
        using var connection = this.CreateConnection(new() { TransmissionTimeout = TimeSpan.FromSeconds(30) });
        try
        {
            using var receiver = connection.TryCreateReceiveTransmission(7, null);
            Assert.NotNull(receiver);
            ReceiveFirstGene(connection, 7, 1, 0);
            Assert.Equal(NetResult.Success, receiver.Result);

            receiver.ReceivedOrDisposedMics = Mics.FastSystem - Mics.FromSeconds(3);
            connection.CleanTransmission();
            Assert.Same(receiver, FindRecord(connection, 7));

            receiver.ReceivedOrDisposedMics = Mics.FastSystem - Mics.FromMilliseconds(5_500);
            connection.CleanTransmission();
            Assert.Null(FindRecord(connection, 7));
        }
        finally
        {
            connection.CloseAllTransmission();
        }
    }

    [Fact]
    public void ResentGeneForACompletedTransmissionIsNotASignOfLife()
    {// A knock keeps the connection alive only for a transmission that is still being received.
        using var connection = this.CreateConnection(new());
        try
        {
            using var active = connection.TryCreateReceiveTransmission(7, null);
            using var completed = connection.TryCreateReceiveTransmission(8, null);
            Assert.NotNull(active);
            Assert.NotNull(completed);
            ReceiveFirstGene(connection, 8, 1, 0);
            Assert.True(completed.IsDisposed);

            var refresh = typeof(Connection).GetMethod("RefreshReceiveTransmission", PrivateInstance)!;
            var stale = Mics.FastSystem - Mics.FromSeconds(4);
            active.ReceivedOrDisposedMics = stale;
            completed.ReceivedOrDisposedMics = stale;
            var receivers = GetField<ReceiveTransmission.GoshujinClass>(connection, "receiveTransmissions");
            using (receivers.LockObject.EnterScope())
            {
                Assert.True((bool)refresh.Invoke(connection, [active])!);
                Assert.False((bool)refresh.Invoke(connection, [completed])!);
            }

            Assert.True(active.ReceivedOrDisposedMics > stale);
            Assert.True(completed.ReceivedOrDisposedMics > stale);
        }
        finally
        {
            connection.CloseAllTransmission();
        }
    }

    [Fact]
    public void DisposingARecordAgainKeepsTheRecordsOrderedByTime()
    {
        using var connection = this.CreateConnection(new());
        try
        {
            var first = connection.TryCreateReceiveTransmission(7, null);
            var second = connection.TryCreateReceiveTransmission(8, null);
            Assert.NotNull(first);
            Assert.NotNull(second);
            ReceiveFirstGene(connection, 7, 1, 0);
            ReceiveFirstGene(connection, 8, 1, 0);
            Assert.Equal([first, second], GetDisposedRecords(connection));

            // The caller releases the first response late, which stamps the record again.
            first.ReceivedOrDisposedMics = Mics.FastSystem - Mics.FromSeconds(6);
            second.ReceivedOrDisposedMics = Mics.FastSystem - Mics.FromMilliseconds(5_500);
            first.Dispose();
            Assert.Equal([second, first], GetDisposedRecords(connection));

            // The younger record must not keep the older one from being released.
            connection.CleanTransmission();
            Assert.Null(FindRecord(connection, 8));
            Assert.Same(first, FindRecord(connection, 7));
        }
        finally
        {
            connection.CloseAllTransmission();
        }
    }

    [Fact]
    public void TransmissionIdsDoNotRepeat()
    {// With random ids, about ten of these repeat an earlier one (birthday bound).
        using var connection = this.CreateConnection(new());
        var ids = new HashSet<uint>();
        for (var i = 0; i < 300_000; i++)
        {
            using var transmission = connection.TryCreateSendTransmission();
            Assert.NotNull(transmission);
            Assert.NotEqual(0u, transmission.TransmissionId);
            Assert.True(ids.Add(transmission.TransmissionId));
        }

        Assert.Equal(0, connection.SendTransmissionsCount);
    }

    [Fact]
    public void NewRequestDoesNotMeetTheRecordOfAnEarlierResponse()
    {// The record of a finished response stays registered under its id for a while. A new request must not get that id: its response could not be received.
        using var connection = this.CreateConnection(new());
        try
        {
            ReceiveTransmission? last = null;
            for (var i = 0; i < 5_000; i++)
            {
                using var request = connection.TryCreateSendTransmission();
                Assert.NotNull(request);
                using var response = connection.TryCreateReceiveTransmission(request.TransmissionId, null);
                Assert.NotNull(response);
                Assert.Equal(request.TransmissionId, response.TransmissionId);
                last = response;
            }

            Assert.Same(last, FindRecord(connection, last!.TransmissionId)); // Released, but still registered.
        }
        finally
        {
            connection.CloseAllTransmission();
        }
    }

    [Fact]
    public void TransmissionIdSkipsZeroAndIdsInUse()
    {
        using var connection = this.CreateConnection(new());
        var field = typeof(Connection).GetField("lastTransmissionId", PrivateInstance);
        Assert.NotNull(field);

        uint first;
        uint second;
        using (var transmission = connection.TryCreateSendTransmission())
        {
            first = transmission!.TransmissionId;
        }

        using (var transmission = connection.TryCreateSendTransmission())
        {
            second = transmission!.TransmissionId;
        }

        // An odd step reaches every id before one repeats.
        var step = unchecked(second - first);
        Assert.Equal(1u, step & 1);
        Assert.Equal(second, (uint)field.GetValue(connection)!);

        // Zero is not a valid id.
        field.SetValue(connection, unchecked(0u - step));
        using (var transmission = connection.TryCreateSendTransmission())
        {
            Assert.Equal(step, transmission!.TransmissionId);
        }

        // A server connection also registers the ids that the client chose for the responses.
        using var occupied = connection.TryCreateSendTransmission(unchecked(step + step));
        Assert.NotNull(occupied);
        using var next = connection.TryCreateSendTransmission();
        Assert.NotNull(next);
        Assert.Equal(unchecked(step + step + step), next.TransmissionId);
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    [InlineData(1_000u)]
    public void ReceiveTransmissionGapStillSeparatesResponsesFromRequests(uint gap)
    {// NetTerminal.SetReceiveTransmissionGapForTest() makes a client miss its responses. No response may reach the receiver of another request instead.
        var terminal = new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, this.fixture.NetUnit.NetTerminal);
        terminal.SetReceiveTransmissionGapForTest(gap);
        using var connection = this.CreateConnection(new(), terminal);
        try
        {
            var requests = new HashSet<uint>();
            var receivers = new HashSet<uint>();
            for (var i = 0; i < 5_000; i++)
            {
                using var request = connection.TryCreateSendTransmission();
                Assert.NotNull(request);
                using var receiver = connection.TryCreateReceiveTransmission(request.TransmissionId, null);
                Assert.NotNull(receiver);
                Assert.Equal(request.TransmissionId + gap, receiver.TransmissionId);
                requests.Add(request.TransmissionId);
                receivers.Add(receiver.TransmissionId);
            }

            // The server responds with the id of the request.
            Assert.False(requests.Overlaps(receivers));
        }
        finally
        {
            connection.CloseAllTransmission();
        }
    }

    private static T GetField<T>(object target, string name)
    {
        for (var type = target.GetType(); type is not null; type = type.BaseType)
        {
            if (type.GetField(name, PrivateInstance) is { } field)
            {
                return (T)field.GetValue(target)!;
            }
        }

        throw new MissingFieldException(target.GetType().FullName, name);
    }

    private static ReceiveTransmission? FindRecord(Connection connection, uint transmissionId)
    {
        var receivers = GetField<ReceiveTransmission.GoshujinClass>(connection, "receiveTransmissions");
        using (receivers.LockObject.EnterScope())
        {
            return receivers.TransmissionIdChain.FindFirst(transmissionId);
        }
    }

    private static List<ReceiveTransmission> GetDisposedRecords(Connection connection)
    {// From the record that is released first.
        var list = new List<ReceiveTransmission>();
        foreach (var x in GetField<UnorderedLinkedList<ReceiveTransmission>>(connection, "receiveDisposedList"))
        {
            list.Add(x);
        }

        return list;
    }

    private static void ReceiveFirstGene(Connection connection, uint transmissionId, int totalGenes, ulong dataId)
    {// The first packet of a block. A block of one gene is complete with it.
        var length = FirstGeneFrame.LengthExcludingFrameType + (totalGenes == 1 ? 1 : FirstGeneFrame.MaxGeneLength);
        var packet = BytePool.Default.Rent(length).AsMemory(0, length);
        packet.Span.Clear();
        BitConverter.TryWriteBytes(packet.Span.Slice(2), transmissionId);
        BitConverter.TryWriteBytes(packet.Span.Slice(6), (ushort)DataControl.Valid);
        BitConverter.TryWriteBytes(packet.Span.Slice(12), totalGenes);
        BitConverter.TryWriteBytes(packet.Span.Slice(20), dataId); // DataKind 0 (block) precedes it.
        connection.ProcessReceive_FirstGene(packet);
        packet.Return();
    }

    private static void ReceiveFollowingGene(Connection connection, uint transmissionId, int position, int payloadLength)
    {
        var length = FollowingGeneFrame.LengthExcludingFrameType + payloadLength;
        var packet = BytePool.Default.Rent(length).AsMemory(0, length);
        packet.Span.Clear();
        BitConverter.TryWriteBytes(packet.Span, transmissionId);
        BitConverter.TryWriteBytes(packet.Span.Slice(4), (ushort)DataControl.Valid);
        BitConverter.TryWriteBytes(packet.Span.Slice(6), position);
        connection.ProcessReceive_FollowingGene(packet);
        packet.Return();
    }

    private CountingResponder RegisterResponder()
    {// A registered responder cannot be replaced, so each test uses its own id.
        var responder = new CountingResponder((ulong)Interlocked.Increment(ref lastDataId));
        this.fixture.NetUnit.Responders.Register(responder);
        return responder;
    }

    private ClientConnection CreateConnection(ConnectionAgreement agreement, ConnectionTerminal? connectionTerminal = null)
    {// The connection belongs to a terminal that does not run, so nothing cleans it or sends its queued acknowledgements meanwhile.
        var terminal = this.fixture.NetUnit.NetTerminal;
        connectionTerminal ??= new ConnectionTerminal(this.fixture.NetUnit.ServiceProvider, terminal);
        var endpoint = new NetEndpoint(0, new IPEndPoint(IPAddress.Loopback, 12345));
        var connection = new ClientConnection(terminal.PacketTerminal, connectionTerminal, 12345, new NetNode(new NetAddress(endpoint), Alternative.PublicKey), endpoint);
        connection.Initialize(agreement, new byte[Connection.EmbryoSize]);
        return connection;
    }

    private sealed class CountingResponder : INetResponder
    {
        private int count;

        public CountingResponder(ulong dataId) => this.DataId = dataId;

        public ulong DataId { get; }

        public int Count => Volatile.Read(ref this.count);

        public void Respond(TransmissionContext transmissionContext)
        {// No response: the test only counts how often the request is handled.
            Interlocked.Increment(ref this.count);
            transmissionContext.Return();
        }
    }
}
