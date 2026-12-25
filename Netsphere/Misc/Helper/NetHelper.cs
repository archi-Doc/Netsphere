// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using Netsphere.Core;
using Netsphere.Crypto;
using Netsphere.Packet;
using Tinyhand.IO;

#pragma warning disable SA1202

namespace Netsphere;

/// <summary>
/// Provides serialization, connection, and stream conversion helpers.
/// </summary>
public static class NetHelper
{
    internal const int BurstGenes = 3;
    internal const char Quote = '\"';
    internal const string TripleQuotes = "\"\"\"";
    private const int StreamBufferSize = 1024 * 1024 * 4; // 4 MB

    /// <summary>
    /// Gets the time until a waiting operation checks its state again.
    /// </summary>
    /// <param name="startingTimestamp">The <see cref="Stopwatch"/> timestamp at which the operation started.</param>
    /// <param name="timeout">The time limit of the operation. A negative value waits indefinitely.</param>
    /// <returns>At most <see cref="NetConstants.WaitIntervalTimeSpan"/>, or <see cref="TimeSpan.Zero"/> once the time limit has passed.</returns>
    internal static TimeSpan GetWaitInterval(long startingTimestamp, TimeSpan timeout)
    {
        if (timeout < TimeSpan.Zero)
        {
            return NetConstants.WaitIntervalTimeSpan;
        }

        var remaining = timeout - Stopwatch.GetElapsedTime(startingTimestamp);
        if (remaining <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        // Timers truncate to milliseconds. Round up, so that the last fraction does not turn into a busy loop.
        return remaining < NetConstants.WaitIntervalTimeSpan
            ? TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds))
            : NetConstants.WaitIntervalTimeSpan;
    }

    /// <summary>
    /// Signs an object with the current time and a salt.
    /// </summary>
    /// <typeparam name="T">The type of the object.</typeparam>
    /// <param name="seedKey">The secret key of the signer.</param>
    /// <param name="value">The object, which receives the public key, the time, the salt, and the signature.</param>
    /// <param name="salt">The salt. The receiver verifies it with <see cref="ValidateAndVerify{T}(T, ulong)"/>.<br/>
    /// To bind the object to a connection, use <see cref="Sign{T}(SeedKey, T, Connection)"/> instead of passing <see cref="Connection.EmbryoSalt"/>, which is the same in both directions of a bidirectional connection.</param>
    /// <returns><see langword="true"/>.</returns>
    public static bool SignWithSalt<T>(this SeedKey seedKey, T value, ulong salt)
        where T : ITinyhandSerializable<T>, ISignAndVerify
    {
        value.Salt = salt;
        seedKey.Sign(value);
        return true;
    }

    /// <summary>
    /// Computes the hash of an object with BLAKE3 (32 bytes).
    /// </summary>
    /// <typeparam name="T">The type of the object.</typeparam>
    /// <param name="value">The object, or <see langword="null"/>.</param>
    /// <param name="level">Members whose <c>Level</c> is higher are excluded.</param>
    /// <returns>The hash.</returns>
    public static Identifier GetIdentifier<T>(this T? value, int level = TinyhandWriter.DefaultSignatureLevel)
        where T : ITinyhandSerializable
    {
        var writer = TinyhandWriter.CreateFromThreadStaticBuffer();
        writer.Level = level;
        try
        {
            if (value is null)
            {
                writer.WriteNil();
            }
            else
            {
                value.Serialize(ref writer, TinyhandSerializerOptions.Signature);
            }

            writer.FlushAndGetReadOnlySpan(out var span, out _);
            var identifier = new Identifier(Blake3.Get256UInt64(span));
            return identifier;
        }
        finally
        {
            writer.Dispose();
        }
    }

    /*public static Identifier GetIdentifier<T>(this T? value, int level = TinyhandWriter.DefaultSignatureLevel)
        where T : ITinyhandSerializable<T>
    {
        var writer = TinyhandWriter.CreateFromThreadStaticBuffer();
        writer.Level = level;
        try
        {
            TinyhandSerializer.SerializeObject(ref writer, value, TinyhandSerializerOptions.Signature);
            writer.FlushAndGetReadOnlySpan(out var span, out _);
            var identifier = new Identifier(Blake3.Get256UInt64(span));
            return identifier;
        }
        finally
        {
            writer.Dispose();
        }
    }*/

    /// <summary>
    /// Gets an IPv6 address of this computer that is neither temporary nor local (Windows only).
    /// </summary>
    /// <param name="ipv6">The address.</param>
    /// <returns><see langword="true"/> if there is such an address.</returns>
    [SupportedOSPlatform("windows")]
    public static bool TryGetStaticIpv6Address([MaybeNullWhen(false)] out IPAddress ipv6)
    {
        try
        {
            foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces().Where(x => x.OperationalStatus == OperationalStatus.Up))
            {
                var properties = networkInterface.GetIPProperties();
                foreach (var unicast in properties.UnicastAddresses)
                {
                    var address = unicast.Address;
                    if (IsStaticIpv6Address(address, unicast.SuffixOrigin))
                    {
                        ipv6 = address;
                        return true;
                    }
                }
            }
        }
        catch
        {
        }

        ipv6 = default;
        return false;
    }

    /// <summary>
    /// Determines whether an address of a network interface is an IPv6 address that is neither temporary nor local.
    /// </summary>
    /// <param name="address">The address.</param>
    /// <param name="suffixOrigin">How the interface obtained the suffix of the address. A random suffix marks a temporary address.</param>
    /// <returns><see langword="true"/> if the IPv6 socket can be bound to the address.</returns>
    internal static bool IsStaticIpv6Address(IPAddress address, SuffixOrigin suffixOrigin)
    {// The loopback interface is up as well, and ::1 (a well-known suffix) is neither link-local nor site-local. A socket bound to it receives nothing from other hosts and cannot send to them.
        return suffixOrigin != SuffixOrigin.Random &&
            address.AddressFamily == AddressFamily.InterNetworkV6 &&
            !address.IsIPv6LinkLocal &&
            !address.IsIPv6SiteLocal &&
            !IPAddress.IsLoopback(address);
    }

    /// <summary>
    /// Parses a node, or parses an address and asks the node for its public key.
    /// </summary>
    /// <param name="netTerminal">The terminal.</param>
    /// <param name="nodeString">The text of a <see cref="NetNode"/> or a <see cref="NetAddress"/>.</param>
    /// <returns>The node, or <see langword="null"/>. An address is resolved only if <see cref="NetBase.AllowUnsafeConnection"/> is <see langword="true"/> on both nodes, and the key is not verified.</returns>
    public static async Task<NetNode?> TryGetNetNode(NetTerminal netTerminal, string nodeString)
    {
        if (NetNode.TryParse(nodeString, out var netNode, out _))
        {
            return netNode;
        }

        if (!NetAddress.TryParse(nodeString, out var netAddress, out _))
        {
            return null;
        }

        return await netTerminal.UnsafeGetNetNode(netAddress).ConfigureAwait(false);
    }

    /// <summary>
    /// Determines whether a result is an error, that is, neither <see cref="NetResult.Success"/> nor <see cref="NetResult.Completed"/>.
    /// </summary>
    /// <param name="result">The result.</param>
    /// <returns><see langword="true"/> if the result is an error.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsError(this NetResult result)
        => result != NetResult.Success && result != NetResult.Completed;

    /// <summary>
    /// Copies a network stream to a <see cref="Stream"/>, for example a file.
    /// </summary>
    /// <param name="receiveStream">The source, which is read to its end.</param>
    /// <param name="stream">The destination. It is not disposed.</param>
    /// <param name="cancellationToken">Cancels the operation and abandons the source.</param>
    /// <returns><see cref="NetResult.Success"/> if the whole stream was copied. Exceptions of the destination are thrown after the source has been released.</returns>
    public static async Task<NetResult> ReceiveStreamToStream(ReceiveStream receiveStream, Stream stream, CancellationToken cancellationToken = default)
    {
        var result = NetResult.UnknownError;
        var rentArray = BytePool.Default.Rent(StreamBufferSize);
        try
        {
            while (true)
            {
                (result, var written) = await receiveStream.Receive(rentArray.AsMemory().Memory, cancellationToken).ConfigureAwait(false);
                if (written > 0)
                {
                    await stream.WriteAsync(rentArray.AsMemory(0, written).Memory, cancellationToken).ConfigureAwait(false);
                }

                if (result == NetResult.Success)
                {// Continue
                }
                else if (result == NetResult.Completed)
                {// Completed
                    result = NetResult.Success;
                    break;
                }
                else
                {// Error
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            receiveStream.Dispose();
            result = NetResult.Canceled;
        }
        catch
        {// The destination failed: release the stream instead of keeping its transmission until it expires.
            receiveStream.Dispose();
            throw;
        }
        finally
        {
            rentArray.Return();
        }

        return result;
    }

    /// <summary>
    /// Copies an upload to a <see cref="Stream"/>, for example a file. Call <see cref="ReceiveStream{TResponse}.SendAndDispose"/> afterwards.
    /// </summary>
    /// <typeparam name="TResponse">The type of the response.</typeparam>
    /// <param name="receiveStream">The source, which is read to its end.</param>
    /// <param name="stream">The destination. It is not disposed.</param>
    /// <param name="cancellationToken">Cancels the operation and abandons the source.</param>
    /// <returns><see cref="NetResult.Success"/> if the whole stream was copied. Exceptions of the destination are thrown after the source has been released.</returns>
    public static Task<NetResult> ReceiveStreamToStream<TResponse>(ReceiveStream<TResponse> receiveStream, Stream stream, CancellationToken cancellationToken = default)
        => ReceiveStreamToStream(receiveStream.BaseStream, stream, cancellationToken);

    /// <summary>
    /// Copies a <see cref="Stream"/> to a network stream and completes it.
    /// </summary>
    /// <param name="stream">The source, which is read to its end. It is not disposed.</param>
    /// <param name="sendStream">The destination. Its maximum length must not be shorter than the source.</param>
    /// <param name="cancellationToken">Cancels the operation and the network stream.</param>
    /// <returns><see cref="NetResult.Success"/> if the peer received the whole stream. Exceptions of the source are thrown after the network stream has been canceled.</returns>
    public static async Task<NetResult> StreamToSendStream(Stream stream, SendStream sendStream, CancellationToken cancellationToken = default)
    {
        var result = NetResult.Success;
        var rentArray = BytePool.Default.Rent(StreamBufferSize);
        try
        {
            int length;
            while ((length = await stream.ReadAsync(rentArray.AsMemory().Memory, cancellationToken).ConfigureAwait(false)) > 0)
            {
                result = await sendStream.Send(rentArray.AsMemory(0, length).Memory, cancellationToken).ConfigureAwait(false);
                if (result.IsError())
                {
                    return result;
                }
            }

            result = await sendStream.Complete(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {// The caller's token may already be canceled, which would skip the Cancel frame and leave the peer waiting until its timeout.
            await TryCancel(sendStream).ConfigureAwait(false);
            result = NetResult.Canceled;
        }
        catch
        {// A source stream failure is not a cancellation: tell the peer, then surface the exception to the caller.
            await TryCancel(sendStream).ConfigureAwait(false);
            throw;
        }
        finally
        {
            rentArray.Return();
        }

        return result;
    }

    /// <summary>
    /// Copies a <see cref="Stream"/> to a network stream, completes it, and waits for the response.
    /// </summary>
    /// <typeparam name="TReceive">The type of the response.</typeparam>
    /// <param name="stream">The source, which is read to its end. It is not disposed.</param>
    /// <param name="sendStream">The destination. Its maximum length must not be shorter than the source.</param>
    /// <param name="cancellationToken">Cancels the operation and the network stream.</param>
    /// <returns>The result and the response. Exceptions of the source are thrown after the network stream has been canceled.</returns>
    public static async Task<NetResultAndValue<TReceive>> StreamToSendStream<TReceive>(Stream stream, SendStreamAndReceive<TReceive> sendStream, CancellationToken cancellationToken = default)
    {
        var result = NetResult.Success;
        var rentArray = BytePool.Default.Rent(StreamBufferSize);
        try
        {
            int length;
            while ((length = await stream.ReadAsync(rentArray.AsMemory().Memory, cancellationToken).ConfigureAwait(false)) > 0)
            {
                result = await sendStream.Send(rentArray.AsMemory(0, length).Memory, cancellationToken).ConfigureAwait(false);
                if (result.IsError())
                {
                    return new(result);
                }
            }

            var r = await sendStream.CompleteSendAndReceive(cancellationToken).ConfigureAwait(false);
            return r;
        }
        catch (OperationCanceledException)
        {// The caller's token may already be canceled, which would skip the Cancel frame and leave the peer waiting until its timeout.
            await TryCancel(sendStream).ConfigureAwait(false);
            result = NetResult.Canceled;
        }
        catch
        {// A source stream failure is not a cancellation: tell the peer, then surface the exception to the caller.
            await TryCancel(sendStream).ConfigureAwait(false);
            throw;
        }
        finally
        {
            rentArray.Return();
        }

        return new(result);
    }

    private static async Task TryCancel(SendStreamBase sendStream)
    {// Best effort: the original failure must not be replaced by a cancellation failure.
        try
        {
            using var timeout = new CancellationTokenSource(NetConstants.DefaultTransmissionTimeout);
            await sendStream.Cancel(timeout.Token).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    /// <summary>
    /// Reads the result of a call. Generated code uses this method.
    /// </summary>
    /// <param name="dataId">The data id of the response, which holds the result if there is no payload.</param>
    /// <param name="span">The payload.</param>
    /// <param name="value">The result.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void DeserializeNetResult(ulong dataId, ReadOnlySpan<byte> span, out NetResult value)
    {
        if (span.Length == 1)
        {
            value = (NetResult)span[0];
        }
        else
        {
            value = (NetResult)dataId;
        }
    }

    /// <summary>
    /// Reads a result written by <see cref="SerializeNetResult(NetResult, out BytePool.RentedMemory)"/>.
    /// </summary>
    /// <param name="span">The payload.</param>
    /// <param name="value">The result.</param>
    /// <returns><see langword="true"/> if the payload has the length of a result.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryDeserializeNetResult(ReadOnlySpan<byte> span, out NetResult value)
    {
        if (span.Length == 1)
        {
            value = (NetResult)span[0];
            return true;
        }
        else
        {
            value = default;
            return false;
        }
    }

    /// <summary>
    /// Serializes a transport result into a one-byte pooled lease.
    /// </summary>
    /// <param name="value">The result code.</param>
    /// <param name="rentMemory">The owned buffer; return it after use.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void SerializeNetResult(NetResult value, out BytePool.RentedMemory rentMemory)
    {
        rentMemory = BytePool.Default.Rent(1).AsMemory(0, 1);
        rentMemory.Span[0] = (byte)value;
    }

    /// <summary>
    /// Serializes a value with Tinyhand into an owned pooled buffer.
    /// </summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="value">The value to serialize.</param>
    /// <param name="rentMemory">The lease to return after use, or an empty value on failure.</param>
    /// <returns>Whether serialization succeeded.</returns>
    public static bool TrySerialize<T>(T value, out BytePool.RentedMemory rentMemory)
    {
        var writer = TinyhandWriter.CreateFromBytePool();
        try
        {
            TinyhandSerializer.Serialize(ref writer, value, TinyhandSerializerOptions.Standard);
            rentMemory = writer.FlushAndGetRentMemory();
            return true;
        }
        catch
        {
            rentMemory = default;
            return false;
        }
        finally
        {
            writer.Dispose();
        }
    }

    /// <summary>
    /// Serializes a value with a four-byte payload length prefix for stream transport.
    /// </summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="value">The value to serialize.</param>
    /// <param name="rentMemory">The owned prefix and payload; return the lease after use.</param>
    /// <returns>Whether serialization succeeded; failure returns an empty lease.</returns>
    public static bool TrySerializeWithLength<T>(T value, out BytePool.RentedMemory rentMemory)
    {
        var writer = TinyhandWriter.CreateFromBytePool();
        try
        {
            writer.Advance(4); // sizeof(int)
            TinyhandSerializer.Serialize(ref writer, value, TinyhandSerializerOptions.Standard);

            rentMemory = writer.FlushAndGetRentMemory();
            BitConverter.TryWriteBytes(rentMemory.Span, rentMemory.Length - sizeof(int));
            return true;
        }
        catch
        {
            rentMemory = default;
            return false;
        }
        finally
        {
            writer.Dispose();
        }
    }

    /// <summary>
    /// Deserializes a value with Tinyhand. Generated code uses this method.
    /// </summary>
    /// <typeparam name="T">The type of the value.</typeparam>
    /// <param name="rentMemory">The payload. This method does not return it.</param>
    /// <param name="value">The value.</param>
    /// <returns><see langword="true"/> if the payload is valid.</returns>
    public static bool Deserialize<T>(BytePool.RentedMemory rentMemory, out T? value)
    {
        try
        {
            value = TinyhandSerializer.Deserialize<T>(rentMemory.Memory.Span, TinyhandSerializerOptions.Standard);
            return true;
        }
        catch
        {
            value = default;
            return false;
        }
    }

    /// <summary>
    /// Deserializes a value with Tinyhand.
    /// </summary>
    /// <typeparam name="T">The type of the value.</typeparam>
    /// <param name="rentMemory">The payload. This method does not return it.</param>
    /// <param name="value">The value.</param>
    /// <returns><see langword="true"/> if the payload is valid.</returns>
    public static bool TryDeserialize<T>(BytePool.RentedMemory rentMemory, [MaybeNullWhen(false)] out T value)
        => TinyhandSerializer.TryDeserialize<T>(rentMemory.Memory.Span, out value, TinyhandSerializerOptions.Standard);

    /// <summary>
    /// Deserializes a value with Tinyhand.
    /// </summary>
    /// <typeparam name="T">The type of the value.</typeparam>
    /// <param name="rentMemory">The payload. This method does not return it.</param>
    /// <param name="value">The value.</param>
    /// <returns><see langword="true"/> if the payload is valid.</returns>
    public static bool TryDeserialize<T>(BytePool.RentedReadOnlyMemory rentMemory, [MaybeNullWhen(false)] out T value)
        => TinyhandSerializer.TryDeserialize<T>(rentMemory.Memory.Span, out value, TinyhandSerializerOptions.Standard);

    /// <summary>
    /// Signs an object with the current time. The signature is valid on every connection.
    /// </summary>
    /// <typeparam name="T">The type of the object.</typeparam>
    /// <param name="seedKey">The secret key of the signer.</param>
    /// <param name="value">The object, which receives the public key, the time, and the signature. Its salt is not changed.</param>
    public static void Sign<T>(this SeedKey seedKey, T value)
        where T : ITinyhandSerializable<T>, ISignAndVerify
    {
        var writer = TinyhandWriter.CreateFromThreadStaticBuffer();
        writer.Level = TinyhandWriter.DefaultSignatureLevel;
        try
        {
            value.PublicKey = seedKey.GetSignaturePublicKey();
            value.SignedMics = Mics.FastCorrected;

            TinyhandSerializer.SerializeObject(ref writer, value, TinyhandSerializerOptions.Signature);
            writer.FlushAndGetReadOnlySpan(out var span, out _);

            var sign = new byte[CryptoSign.SignatureSize];
            seedKey.Sign(span, sign);
            value.Signature = sign;
        }
        finally
        {
            writer.Dispose();
        }
    }

    /// <summary>
    /// Signs an object with the current time and the salt of a connection. The signature is valid only on that connection and in its direction.
    /// </summary>
    /// <typeparam name="T">The type of the object.</typeparam>
    /// <param name="seedKey">The secret key of the signer.</param>
    /// <param name="value">The object, which receives the public key, the time, the salt, and the signature.</param>
    /// <param name="connection">The connection through which the object is sent. The receiver verifies it with <see cref="ValidateAndVerify{T}(T, Connection)"/>.</param>
    /// <remarks>The salt depends on the direction of a bidirectional connection (see <see cref="Connection.SignWithSalt{T}(T, SeedKey)"/>), so that the peer cannot present the object as its own.</remarks>
    public static void Sign<T>(this SeedKey seedKey, T value, Connection connection)
        where T : ITinyhandSerializable<T>, ISignAndVerify
    {
        value.Salt = connection.TokenSalt;
        seedKey.Sign(value);
    }

    /// <summary>
    /// Validates the object and verifies its signature and expected salt.
    /// </summary>
    /// <typeparam name="T">The type of the object.</typeparam>
    /// <param name="value">The object to be verified.</param>
    /// <param name="salt">The salt value to compare with the object's salt.</param>
    /// <returns>Whether validation, salt comparison, and signature verification succeeded.</returns>
    public static bool ValidateAndVerify<T>(this T value, ulong salt)
        where T : ITinyhandSerializable<T>, ISignAndVerify
        => value.Salt == salt && ValidateAndVerify(value);

    /// <summary>
    /// Validates the object and verifies its signature against the connection salt, which <see cref="Sign{T}(SeedKey, T, Connection)"/> sets.
    /// </summary>
    /// <typeparam name="T">The type of the object.</typeparam>
    /// <param name="value">The object to be verified.</param>
    /// <param name="connection">The connection through which the object was received. An object that was signed for the other direction of a bidirectional connection is not valid.</param>
    /// <returns>Whether validation, salt comparison, and signature verification succeeded.</returns>
    public static bool ValidateAndVerify<T>(this T value, Connection connection)
       where T : ITinyhandSerializable<T>, ISignAndVerify
       => value.Salt == connection.TokenSalt && ValidateAndVerify(value);

    /// <summary>
    /// Validates the object and verifies its signature.
    /// </summary>
    /// <param name="value">The object to be verified.</param>
    /// <typeparam name="T">The type of the object.</typeparam>
    /// <returns>True on success; otherwise, false.</returns>
    private static bool ValidateAndVerify<T>(T value)
        where T : ITinyhandSerializable<T>, ISignAndVerify
    {
        if (!value.Validate())
        {
            return false;
        }

        var writer = TinyhandWriter.CreateFromBytePool();
        writer.Level = TinyhandWriter.DefaultSignatureLevel;
        try
        {
            TinyhandSerializer.SerializeObject(ref writer, value, TinyhandSerializerOptions.Signature);
            writer.FlushAndGetReadOnlySpan(out var span, out _);
            return value.PublicKey.Verify(span, value.Signature);
        }
        finally
        {
            writer.Dispose();
        }
    }

    /// <summary>
    /// Gets the data id that block requests use for a pair of types.
    /// </summary>
    /// <typeparam name="TSend">The type of the request.</typeparam>
    /// <typeparam name="TReceive">The type of the response.</typeparam>
    /// <returns>The data id.</returns>
    public static ulong GetDataId<TSend, TReceive>()
        => (ulong)TinyhandTypeIdentifier.GetTypeIdentifier<TSend>() | ((ulong)TinyhandTypeIdentifier.GetTypeIdentifier<TReceive>() << 32);

    /// <summary>
    /// Serializes an object to Base64 (URL-safe).
    /// </summary>
    /// <typeparam name="T">The type of the object.</typeparam>
    /// <param name="value">The object.</param>
    /// <returns>The text.</returns>
    public static string ToBase64<T>(this T value)
        where T : ITinyhandSerializable<T>
    {
        return FastBase64Url.EncodeToString(TinyhandSerializer.SerializeObject(value));
    }

    /// <summary>
    /// Gets the lower 16 bits as four hexadecimal digits, for logs.
    /// </summary>
    /// <param name="gene">The value.</param>
    /// <returns>The text.</returns>
    public static string To4Hex(this ulong gene) => $"{(ushort)gene:x4}";

    /// <summary>
    /// Gets the lower 16 bits as four hexadecimal digits, for logs.
    /// </summary>
    /// <param name="id">The value.</param>
    /// <returns>The text.</returns>
    public static string To4Hex(this uint id) => $"{(ushort)id:x4}";

    /* Implemented in SimpleCommandLine
    public static string TrimQuotes(this string text)
    {
        if (text.Length >= 6 && text.StartsWith(TripleQuotes) && text.EndsWith(TripleQuotes))
        {
            return text.Substring(3, text.Length - 6);
        }
        else if (text.Length >= 2 && text.StartsWith(Quote) && text.EndsWith(Quote))
        {
            return text.Substring(1, text.Length - 2);
        }

        return text;
    }*/

    /// <summary>
    /// Connects to a node and requests a longer maximum stream length, for command-line tools.
    /// </summary>
    /// <typeparam name="TService">The type of the service.</typeparam>
    /// <param name="netTerminal">The terminal.</param>
    /// <param name="node">The text of a <see cref="NetNode"/>. If it is not valid, the environment variable <c>NodeName</c> is used.</param>
    /// <param name="remotePrivateKey">The secret key that signs the request. If it is not valid, the environment variable <c>RemoteSecretkey</c> is used.</param>
    /// <param name="maxStreamLength">The maximum stream length to request.</param>
    /// <returns>The connection, which the caller disposes, and the service; or <see langword="null"/> values if an argument is not valid, the connection failed, or the server refused the request.</returns>
    public static async Task<(ClientConnection? Connection, TService? Service)> TryGetStreamService<TService>(NetTerminal netTerminal, string node, string remotePrivateKey, long maxStreamLength)
        where TService : INetService, INetServiceWithUpdateAgreement
    {
        // 1st: node, 2nd: EnvironmentVariable 'node'
        if (!NetNode.TryParse(node, out var netNode, out _))
        {
            if (!BaseHelper.TryParseFromEnvironmentVariable<NetNode>(NetConstants.NodeName, out netNode))
            {
                if (node == Alternative.Name ||
                    Environment.GetEnvironmentVariable(NetConstants.NodeName) == Alternative.Name)
                {
                    netNode = await netTerminal.UnsafeGetNetNode(Alternative.NetAddress).ConfigureAwait(false);
                }

                if (netNode is null)
                {
                    return default;
                }
            }
        }

        // 1st: remotePrivateKey, 2nd: EnvironmentVariable 'remoteprivatekey'
        if (!SeedKey.TryParse(remotePrivateKey, out var signaturePrivateKey))
        {
            if (!BaseHelper.TryParseFromEnvironmentVariable<SeedKey>(NetConstants.RemoteSecretKeyName, out signaturePrivateKey))
            {
                return default;
            }
        }

        var connection = await netTerminal.Connect(netNode).ConfigureAwait(false);
        if (connection == null)
        {
            return default;
        }

        try
        {
            var service = connection.GetService<TService>();

            var agreement = connection.Agreement with { MaxStreamLength = maxStreamLength, };
            var token = new CertificateToken<ConnectionAgreement>(agreement);
            connection.SignWithSalt(token, signaturePrivateKey);

            var result = await service.UpdateAgreement(token).ConfigureAwait(false);
            if (result != NetResult.Success)
            {
                connection.Dispose();
                return default;
            }

            return (connection, service);
        }
        catch
        {// The connection is not returned to the caller, so release it here.
            connection.Dispose();
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static (int NumberOfGenes, uint FirstGeneSize, uint LastGeneSize) CalculateGene(long size)
    {// FirstGeneSize, GeneFrame.MaxBlockLength..., LastGeneSize
        if (size <= FirstGeneFrame.MaxGeneLength)
        {
            return (1, (uint)size, 0);
        }

        size -= FirstGeneFrame.MaxGeneLength;
        var numberOfGenes = (int)(size / FollowingGeneFrame.MaxGeneLength);
        var lastGeneSize = (uint)(size % FollowingGeneFrame.MaxGeneLength);
        return (lastGeneSize > 0 ? numberOfGenes + 2 : numberOfGenes + 1, FirstGeneFrame.MaxGeneLength,
            lastGeneSize > 0 ? lastGeneSize : FollowingGeneFrame.MaxGeneLength);
    }
}
