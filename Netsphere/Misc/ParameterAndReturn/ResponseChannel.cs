// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics.CodeAnalysis;
using Tinyhand.IO;

namespace Netsphere;

/// <summary>
/// Receives the response of a service method with a <see cref="ResponseChannel{TResponse}"/> parameter.
/// </summary>
/// <typeparam name="TReceive">The type of the response.</typeparam>
/// <param name="result">The result. It is <see cref="NetResult.Timeout"/> if no response arrived in time, and <see cref="NetResult.Closed"/> if the connection was closed.</param>
/// <param name="value">The response. It is valid only for <see cref="NetResult.Success"/>.</param>
public delegate void ResponseDelegate<TReceive>(NetResult result, TReceive? value);

/// <summary>
/// Exposes response serialization and callback operations for generated RPC code.
/// </summary>
public interface IResponseChannelInternal
{
    /// <summary>
    /// Reports a failure to the callback.
    /// </summary>
    /// <param name="result">The result.</param>
    void Invoke(NetResult result);

    /// <summary>
    /// Reports a response to the callback.
    /// </summary>
    /// <param name="response">The response.</param>
    void Invoke(NetResponse response);

    // internal void SetSendTransmission(SendTransmission sendTransmission);
}

/// <summary>
/// Delivers the response of a service method to a callback, which avoids the allocation of a task.
/// </summary>
/// <typeparam name="TResponse">The type of the response.</typeparam>
/// <remarks>
/// The service method has the form <c>void Method(..., ref ResponseChannel&lt;T&gt; channel)</c>. The server calls <see cref="SetResponse"/> before the method returns, so it cannot be asynchronous.<br/>
/// The callback is called once, also after a failure. It must be short and must not block, because it can run on the receive thread.
/// </remarks>
/// <example>
/// <code>
/// var channel = new ResponseChannel&lt;int&gt;((result, value) =&gt; Console.WriteLine($"{result}: {value}"));
/// connection.GetService&lt;ICallbackService&gt;().Sum(1, 2, ref channel);
/// </code>
/// </example>
[TinyhandObject]
public partial record struct ResponseChannel<TResponse> : IResponseChannelInternal, ITinyhandSerializable<ResponseChannel<TResponse>>, ITinyhandReconstructable<ResponseChannel<TResponse>>, ITinyhandCloneable<ResponseChannel<TResponse>>, ITinyhandSingleLayoutSerializable
{
    // public readonly TResponse? Value;
    // public readonly bool IsValueSet;

    /// <summary>
    /// Gets the response value set by the handler or decoded during deserialization.
    /// </summary>
    public TResponse? Value { get; private set; }

    /// <summary>
    /// Gets the client callback for a response, send failure, or transmission closure.
    /// </summary>
    /// <remarks>Callbacks may run on the receive path, on the thread pool, or during a local send failure. Keep them short and signal completion explicitly.</remarks>
    // public ResponseDelegate<TResponse>? ResponseDelegate { get; private set; }
    public readonly ResponseDelegate<TResponse>? ResponseDelegate;

    /// <summary>
    /// Gets a value indicating whether the service method has set a response.
    /// </summary>
    [MemberNotNullWhen(true, nameof(Value))]
    public bool IsValueSet { get; private set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="ResponseChannel{TResponse}"/> struct for a client.
    /// </summary>
    /// <param name="receiveDelegate">The callback that receives the response, or <see langword="null"/> to ignore it.</param>
    public ResponseChannel(ResponseDelegate<TResponse>? receiveDelegate)
    {
        this.ResponseDelegate = receiveDelegate;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ResponseChannel{TResponse}"/> struct without a callback.
    /// </summary>
    public ResponseChannel()
    {
    }

    private ResponseChannel(TResponse? value, bool isValueSet, ResponseDelegate<TResponse>? responseDelegate)
    {
        this.Value = value;
        this.IsValueSet = isValueSet;
        this.ResponseDelegate = responseDelegate;
    }

    static void ITinyhandSerializable<ResponseChannel<TResponse>>.Serialize(ref TinyhandWriter writer, scoped ref ResponseChannel<TResponse> v, TinyhandSerializerOptions options)
    {
        if (!v.IsValueSet)
        {
            writer.WriteNil();
            return;
        }

        TinyhandSerializer.Serialize<TResponse>(ref writer, v.Value!, options);
    }

    static unsafe void ITinyhandSerializable<ResponseChannel<TResponse>>.Deserialize(ref TinyhandReader reader, scoped ref ResponseChannel<TResponse> v, TinyhandSerializerOptions options)
    {
        if (reader.TryReadNil())
        {
            v.Value = default;
            v.IsValueSet = false;
            return;
        }

        v.Value = TinyhandSerializer.Deserialize<TResponse>(ref reader, options);
        v.IsValueSet = true;
    }

    static void ITinyhandReconstructable<ResponseChannel<TResponse>>.Reconstruct([NotNull] scoped ref ResponseChannel<TResponse> v, TinyhandSerializerOptions options)
    {
    }

    static ResponseChannel<TResponse> ITinyhandCloneable<ResponseChannel<TResponse>>.Clone(scoped ref ResponseChannel<TResponse> v, TinyhandSerializerOptions options)
    {
        return new(TinyhandSerializer.Clone(v.Value), v.IsValueSet, v.ResponseDelegate);
    }

    /// <summary>
    /// Sets the response value before the synchronous service handler returns.
    /// </summary>
    /// <param name="value">The response. It must not be <see langword="null"/>: the client receives <see cref="NetResult.DeserializationFailed"/> if the response is missing.</param>
    public void SetResponse(TResponse value)
    {
        this.Value = value;
        this.IsValueSet = true;
    }

    void IResponseChannelInternal.Invoke(NetResponse response)
    {
        if (response.Result != NetResult.Success)
        {
            this.ResponseDelegate?.Invoke(response.Result, default);
            return;
        }

        if (response.DataId != 0)
        {
            this.ResponseDelegate?.Invoke((NetResult)response.DataId, default);
            return;
        }

        if (response.Received.IsEmpty)
        {
            this.ResponseDelegate?.Invoke(response.Result, default);
            return;
        }

        var span = response.Received.Span;
        TResponse? receiveValue = default;
        var result = response.Result;
        try
        {
            var reader = new TinyhandReader(span);
            if (reader.TryReadNil())
            {
                result = NetResult.DeserializationFailed;
            }
            else
            {
                receiveValue = TinyhandSerializer.Deserialize<TResponse>(ref reader, TinyhandSerializerOptions.Standard);
            }
        }
        catch
        {
            result = NetResult.DeserializationFailed;
        }

        this.ResponseDelegate?.Invoke(result, receiveValue);
    }

    void IResponseChannelInternal.Invoke(NetResult result)
    {
        this.ResponseDelegate?.Invoke(result, default);
    }
}
