// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere.Core;

namespace Netsphere.Responder;

/// <summary>
/// Generates a deterministic response stream from a requested byte count.
/// </summary>
public class TestStreamResponder : INetResponder
{
    /// <summary>
    /// The maximum length of the stream in bytes.
    /// </summary>
    public const int MaxLength = 1024 * 1024 * 100;

    /// <summary>
    /// A shared instance.
    /// </summary>
    public static readonly INetResponder Instance = new TestStreamResponder();

    /// <inheritdoc/>
    public ulong DataId
        => 123456789;

    /// <inheritdoc/>
    public void Respond(TransmissionContext transmissionContext)
    {
        if (!TinyhandSerializer.TryDeserialize<int>(transmissionContext.RentMemory.Memory.Span, out var size))
        {
            transmissionContext.SendResultAndForget(NetResult.DeserializationFailed);
            transmissionContext.Return();
            return;
        }

        transmissionContext.Return(); // Only the size is needed; release the request lease.
        size = Math.Clamp(size, 0, MaxLength);
        if (!transmissionContext.ServerConnection.Agreement.CheckStreamLength(size))
        {
            transmissionContext.SendResultAndForget(NetResult.StreamLengthLimit);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var r = new Xoshiro256StarStar((ulong)size);
                var buffer = new byte[size];
                r.NextBytes(buffer);

                var (result, stream) = transmissionContext.GetSendStream(size, FarmHash.Hash64(buffer));
                if (stream is null)
                {
                    transmissionContext.SendResultAndForget(result);
                }
                else if (await stream.Send(buffer).ConfigureAwait(false) == NetResult.Success)
                {
                    await stream.Complete().ConfigureAwait(false);
                }
            }
            catch
            {
                transmissionContext.SendResultAndForget(NetResult.UnknownError);
            }
        });
    }
}
