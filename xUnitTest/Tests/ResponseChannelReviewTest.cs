// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere;
using Tinyhand;
using Xunit;

namespace xUnitTest;

public class ResponseChannelReviewTest
{
    [Fact]
    public void TheCallbackReceivesTheResultAndTheValue()
    {
        var received = new List<(NetResult Result, string? Value)>();
        IResponseChannelInternal channel = new ResponseChannel<string>((result, value) => received.Add((result, value)));
        channel.Invoke(NetResult.Closed);
        channel.Invoke(new NetResponse(NetResult.Timeout));
        channel.Invoke(new NetResponse(NetResult.Success));
        Assert.Equal([(NetResult.Closed, null), (NetResult.Timeout, null), (NetResult.Success, null)], received);

        received.Clear();
        Assert.True(NetHelper.TrySerialize("response", out var memory));
        channel.Invoke(new NetResponse(NetResult.Success, 0, 0, memory));
        memory.Return();
        Assert.Equal([(NetResult.Success, "response")], received);

        received.Clear();
        Assert.True(NetHelper.TrySerialize(123, out memory)); // Another type
        channel.Invoke(new NetResponse(NetResult.Success, 0, 0, memory));
        memory.Return();
        Assert.Equal([(NetResult.DeserializationFailed, null)], received);
    }

    [Fact]
    public void AChannelWithoutCallbackIgnoresTheResponse()
    {
        IResponseChannelInternal channel = new ResponseChannel<string>();
        channel.Invoke(NetResult.Closed);
        channel.Invoke(new NetResponse(NetResult.Success));
        channel.Invoke(new NetResponse(NetResult.Success, (ulong)NetResult.NotFound, 0, default));
        Assert.False(((ResponseChannel<string>)channel).IsValueSet);
    }

    [Fact]
    public void CloneCopiesTheValueAndKeepsTheCallback()
    {
        ResponseDelegate<int[]> callback = (_, _) => { };
        var channel = new ResponseChannel<int[]>(callback);
        channel.SetResponse([1, 2, 3]);
        var clone = TinyhandSerializer.Clone(channel);
        Assert.True(clone.IsValueSet);
        Assert.Equal([1, 2, 3], clone.Value);
        Assert.NotSame(channel.Value, clone.Value);
        Assert.Same(callback, clone.ResponseDelegate);

        var empty = TinyhandSerializer.Deserialize<ResponseChannel<int[]>>(TinyhandSerializer.Serialize(new ResponseChannel<int[]>(callback)));
        Assert.False(empty.IsValueSet);
        Assert.Null(empty.Value);
    }
}
