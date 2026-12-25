// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Buffers;
using System.Net;
using System.Runtime.InteropServices;
using Arc.Collections;
using Arc.Crypto;
using Netsphere;
using Netsphere.Core;
using Netsphere.Internal;
using Xunit;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// Covers single arguments that the generated code or the stream of an upload transfers in a special form (a result, raw bytes, and null),
/// and the response of an upload that cannot be serialized.
/// </summary>
[Collection(NetFixtureCollection.Name)]
public class ServiceGeneratorFixTest
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30); // Only ends a test that would otherwise wait for the transmission timeout.

    private readonly NetFixture fixture;

    public ServiceGeneratorFixTest(NetFixture fixture)
    {
        this.fixture = fixture;
        this.fixture.NetUnit.Services.EnableNetService<IServiceGeneratorFixService>();
        this.fixture.NetUnit.Services.EnableNetService<IQualityAuditService>();
        while (ServiceGeneratorFixService.Uploads.Reader.TryRead(out _))
        {
        }
    }

    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    #region Result

    [Theory]
    [InlineData(NetResult.Success)]
    [InlineData(NetResult.Timeout)]
    [InlineData(NetResult.NotFound)]
    public async Task ResultAsTheOnlyArgumentIsTransferred(NetResult result)
    {// The generated agent of such a method did not compile, so the service itself is a part of this test.
        using var connection = await this.Connect();
        var service = connection.GetService<IServiceGeneratorFixService>();

        Assert.Equal(result, await service.EchoResult(result));
        Assert.Equal(result, await service.EchoResultWithToken(result, TestToken));

        var stream = await service.DownloadResult(result);
        Assert.NotNull(stream);
        Assert.Equal((ulong)result, stream.DataId);
        using var destination = new MemoryStream();
        Assert.Equal(NetResult.Success, await NetHelper.ReceiveStreamToStream(stream, destination, TestToken).WaitAsync(WaitLimit, TestToken));
        Assert.Equal([(byte)result], destination.ToArray());
    }

    [Fact]
    public async Task ResultArgumentOfAnotherLengthIsRejected()
    {
        using var connection = await this.Connect();
        var methodId = ((ulong)StaticNetService.GetServiceId<IServiceGeneratorFixService>() << 32) | (uint)FarmHash.Hash64($"{typeof(IServiceGeneratorFixService).FullName}.EchoResult(Netsphere.NetResult)");

        Assert.Equal(NetResult.Timeout, await Call([(byte)NetResult.Timeout])); // The form that the proxy sends, which shows that the id is the one of the method.
        Assert.Equal(NetResult.DeserializationFailed, await Call([(byte)NetResult.Timeout, 0]));
        Assert.Equal(NetResult.DeserializationFailed, await Call([]));

        async Task<NetResult> Call(byte[] request)
        {
            var response = await ((IClientConnectionInternal)connection).RpcSendAndReceive(BytePool.RentedMemory.CreateFrom((ReadOnlyMemory<byte>)request), methodId, TestToken);
            try
            {
                Assert.Equal(NetResult.Success, response.Result);
                Assert.True(response.Value.IsEmpty);
                return (NetResult)response.DataId;
            }
            finally
            {
                response.Value.Return();
            }
        }
    }

    #endregion

    #region Bytes

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4096)]
    [InlineData(100_000)] // Several packets
    public async Task MemoryThatIsNotBackedByAnArrayIsTransferred(int length)
    {// The proxy sent an empty block and reported success.
        using var connection = await this.Connect();
        var service = connection.GetService<IServiceGeneratorFixService>();
        var data = CreateData(length);
        using var manager = new OpaqueMemoryManager(data);
        Assert.Equal(length == 0, MemoryMarshal.TryGetArray<byte>(manager.Memory, out _));

        Assert.Equal(data, (await service.EchoMemory(manager.Memory)).ToArray());
        Assert.Equal(data, (await service.EchoReadOnlyMemory(manager.Memory, TestToken)).ToArray());
        Assert.Equal(new(NetResult.Success, length), await service.CountMemory(manager.Memory));

        var slice = manager.Memory.Slice(length / 4, length / 2);
        Assert.Equal(data.AsSpan(length / 4, length / 2).ToArray(), (await service.EchoMemory(slice)).ToArray());
        Assert.Equal(data.AsSpan(length / 4, length / 2).ToArray(), (await service.EchoReadOnlyMemory(slice, TestToken)).ToArray());

        // Memory that is backed by an array is still transferred, too.
        Assert.Equal(data, (await service.EchoMemory(data)).ToArray());
        Assert.Equal(data.AsSpan(length / 4, length / 2).ToArray(), (await service.EchoReadOnlyMemory(data.AsMemory(length / 4, length / 2), TestToken)).ToArray());
        Assert.Equal(new(NetResult.Success, length), await service.CountMemory(data));
    }

    [Fact]
    public async Task NullArrayArrivesAsAnEmptyArray()
    {// The proxy threw ArgumentNullException.
        using var connection = await this.Connect();
        var service = connection.GetService<IServiceGeneratorFixService>();

        var echo = await service.EchoArray(null!);
        Assert.NotNull(echo);
        Assert.Empty(echo);
        Assert.Equal(new(NetResult.Success, 0), await service.CountArray(null!));

        Assert.Equal([1, 2, 3], await service.EchoArray([1, 2, 3]));
        Assert.Equal(new(NetResult.Success, 3), await service.CountArray([1, 2, 3]));
    }

    [Fact]
    public async Task ArrayArgumentNeedsNoHandle()
    {// The proxy wrapped the array in a new RentedArray (40 bytes) for every call.
        using var connection = await this.Connect();
        var service = connection.GetService<IServiceGeneratorFixService>();
        var data = new byte[100];

        // A proxy runs on the calling thread until it waits for the response, so the allocations of this thread are those of the proxy.
        // The two proxies differ only in the type of the argument, and the memory is the larger one of the two.
        // The median excludes calls with other allocations, for example of a pool that has to grow, and calls that need less because their response arrived before the proxy had to wait.
        var array = new long[101];
        var memory = new long[array.Length];
        for (var i = 0; i < array.Length; i++)
        {
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var arrayCall = service.CountArray(data);
            array[i] = GC.GetAllocatedBytesForCurrentThread() - allocated;
            Assert.Equal(new(NetResult.Success, data.Length), await arrayCall);

            allocated = GC.GetAllocatedBytesForCurrentThread();
            var memoryCall = service.CountMemory(data);
            memory[i] = GC.GetAllocatedBytesForCurrentThread() - allocated;
            Assert.Equal(new(NetResult.Success, data.Length), await memoryCall);
        }

        Array.Sort(array);
        Array.Sort(memory);
        Assert.True(array[50] <= memory[50], $"byte[]: {array[50]} bytes, ReadOnlyMemory<byte>: {memory[50]} bytes");
    }

    #endregion

    #region Upload

    [Fact]
    public async Task NullAsTheOnlyArgumentOfAnUploadReachesTheMethod()
    {// The stream rejected the nil block with DeserializationFailed, although the parameter is nullable.
        using var connection = await this.Connect();
        var service = connection.GetService<IServiceGeneratorFixService>();

        foreach (var name in new string?[] { null, "name", })
        {
            var stream = await service.UploadNamed(name, 100);
            Assert.NotNull(stream);
            Assert.Equal(NetResult.Success, await stream.Send(new byte[100], TestToken).WaitAsync(WaitLimit, TestToken));
            Assert.Equal(NetResult.Success, await stream.Complete(TestToken).WaitAsync(WaitLimit, TestToken));
            Assert.True(ServiceGeneratorFixService.Uploads.Reader.TryRead(out var upload)); // Written before the method returned.
            Assert.Equal(name, upload.Name);
            Assert.Equal(100, upload.Length);
        }

        foreach (var option in new int?[] { null, 5, })
        {
            var stream = await service.UploadOption(option, 10);
            Assert.NotNull(stream);
            Assert.Equal(NetResult.Success, await stream.Send(new byte[10], TestToken).WaitAsync(WaitLimit, TestToken));
            Assert.Equal(new(NetResult.Success, option ?? -1), await stream.CompleteSendAndReceive(TestToken).WaitAsync(WaitLimit, TestToken));
        }
    }

    [Fact]
    public async Task NullForANonNullableArgumentOfAnUploadIsRejected()
    {// The generated agent rejects what the stream now accepts.
        using var connection = await this.Connect();
        var service = connection.GetService<IServiceGeneratorFixService>();

        var stream = await service.UploadRequired(null!, 100);
        Assert.NotNull(stream);
        Assert.Equal(NetResult.DeserializationFailed, await stream.Complete(TestToken).WaitAsync(WaitLimit, TestToken));
        Assert.False(ServiceGeneratorFixService.Uploads.Reader.TryRead(out _)); // The method was not called.

        stream = await service.UploadRequired("name", 100);
        Assert.NotNull(stream);
        Assert.Equal(NetResult.Success, await stream.Complete(TestToken).WaitAsync(WaitLimit, TestToken));
        Assert.True(ServiceGeneratorFixService.Uploads.Reader.TryRead(out var upload));
        Assert.Equal(("name", 0), upload);

        // The same for an upload with a response. This method would throw for null, which the client receives as UnknownError.
        var textStream = await connection.GetService<IQualityAuditService>().PutText(null!, 10);
        Assert.NotNull(textStream);
        Assert.Equal(new(NetResult.Success, NetResult.DeserializationFailed), await textStream.CompleteSendAndReceive(TestToken).WaitAsync(WaitLimit, TestToken));
    }

    [Fact]
    public async Task NilBlockIsReceivedAsNull()
    {
        using var connection = this.CreateUnconnectedConnection();
        using var transmission = new ReceiveTransmission(connection, uint.MaxValue, null, null);
        transmission.SetState_ReceivingStream(100);
        byte[] blocks = [1, 0, 0, 0, 0xc0, 1, 0, 0, 0, 0xc0, 1, 0, 0, 0, 42, 1, 0, 0, 0, 0xc0]; // nil, nil, 42, nil; each with its length.
        var packet = BytePool.Default.Rent(12 + blocks.Length).AsMemory(0, 12 + blocks.Length);
        try
        {
            packet.Span.Clear();
            blocks.CopyTo(packet.Span.Slice(12));
            transmission.ProcessReceive_Gene(DataControl.Valid, 0, packet);
            IReceiveStreamInternal stream = new ReceiveStream(transmission, 0, 100);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
            timeout.CancelAfter(WaitLimit);

            var text = await stream.ReceiveBlock<string?>(timeout.Token);
            Assert.Equal(NetResult.Success, text.Result);
            Assert.Null(text.Value);
            var number = await stream.ReceiveBlock<int?>(timeout.Token);
            Assert.Equal(NetResult.Success, number.Result);
            Assert.Null(number.Value);

            // The stream stays open, and the following block is read from the right position.
            Assert.False(transmission.IsDisposed);
            Assert.Equal(new(NetResult.Success, 42), await stream.ReceiveBlock<int>(timeout.Token));

            // A type that cannot be null still fails.
            Assert.Equal(NetResult.DeserializationFailed, (await stream.ReceiveBlock<int>(timeout.Token)).Result);
            Assert.True(transmission.IsDisposed);
            Assert.Equal(1, packet.Owner!.ReferenceCount);
        }
        finally
        {
            packet.Return();
        }
    }

    #endregion

    #region Response

    [Fact]
    public void FailedSerializationOfAResponseIsRecorded()
    {
        using var client = this.CreateUnconnectedConnection();
        using var server = new ServerConnection(client);
        var context = new TransmissionContext(server, 42, 1, 0, default);

        Assert.Equal(NetResult.SerializationFailed, context.SendAndForget(new UnserializableResponse()));
        Assert.False(context.IsSent); // Nothing was sent, so an error reply can still be sent.
        Assert.Equal(NetResult.SerializationFailed, context.Result); // A fallback reply reports the failure instead of success.
        Assert.Equal(0, server.SendTransmissionsCount);
    }

    [Fact]
    public async Task ResponseOfAnUploadThatCannotBeSerializedIsReported()
    {// The client received Success without a value, as if the method had responded with null.
        using var connection = await this.Connect();
        var stream = await connection.GetService<IServiceGeneratorFixService>().UploadAndFail(10);
        Assert.NotNull(stream);
        Assert.Equal(NetResult.Success, await stream.Send(new byte[10], TestToken).WaitAsync(WaitLimit, TestToken));
        Assert.Equal(new(NetResult.SerializationFailed), await stream.CompleteSendAndReceive(TestToken).WaitAsync(WaitLimit, TestToken));
    }

    #endregion

    private static byte[] CreateData(int length)
    {
        var data = new byte[length];
        new Xoshiro256StarStar((ulong)length + 1).NextBytes(data);
        return data;
    }

    private async Task<ClientConnection> Connect()
    {
        var connection = await this.fixture.NetUnit.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);
        return connection;
    }

    private ClientConnection CreateUnconnectedConnection()
    {
        var terminal = this.fixture.NetUnit.NetTerminal;
        var connection = new ClientConnection(terminal.PacketTerminal, terminal.ConnectionTerminal, 12345, Alternative.NetNode, new(0, new IPEndPoint(IPAddress.Loopback, 12345)));
        connection.Initialize(new ConnectionAgreement { MaxBlockSize = 100_000, MaxStreamLength = 1000, }, new byte[Connection.EmbryoSize]);
        return connection;
    }

    /// <summary>
    /// Memory that is not backed by an array as far as <see cref="MemoryMarshal.TryGetArray{T}(ReadOnlyMemory{T}, out ArraySegment{T})"/> can tell, like native memory or a memory-mapped file.
    /// </summary>
    private sealed class OpaqueMemoryManager(byte[] data) : MemoryManager<byte>
    {
        public override Span<byte> GetSpan() => data;

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();

        public override void Unpin()
        {
        }

        protected override void Dispose(bool disposing)
        {
        }
    }
}
