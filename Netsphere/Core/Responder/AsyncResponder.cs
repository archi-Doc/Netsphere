// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Core;

/// <summary>
/// Handles block requests on the thread pool. Derive from this class if handling a request takes time.
/// </summary>
/// <typeparam name="TSend">The type of the request. It must be serializable by Tinyhand.</typeparam>
/// <typeparam name="TReceive">The type of the response. It must be serializable by Tinyhand.</typeparam>
/// <remarks>Register it with <c>netUnit.Responders.Register(responder)</c>. The client calls <see cref="ClientConnection.SendAndReceive{TSend, TReceive}(TSend, ulong, CancellationToken)"/> with the same types.</remarks>
public abstract class AsyncResponder<TSend, TReceive> : INetResponder
{
    /// <summary>
    /// Gets the id of the handled requests, which is derived from the two types.
    /// </summary>
    public ulong DataId
        => NetHelper.GetDataId<TSend, TReceive>();

    /// <summary>
    /// Handles a request. It runs on the thread pool and may block. Exceptions are reported to the client as <see cref="NetResult.UnknownError"/>.
    /// </summary>
    /// <param name="value">The request.</param>
    /// <returns>The response. If the result is a failure or the value is <see langword="null"/>, the client receives only the result.</returns>
    public virtual NetResultAndValue<TReceive> RespondAsync(TSend value) => default;

    /// <inheritdoc/>
    public void Respond(TransmissionContext transmissionContext)
    {
        if (!TinyhandSerializer.TryDeserialize<TSend>(transmissionContext.RentMemory.Memory.Span, out var t))
        {
            transmissionContext.Return();
            transmissionContext.SendResultAndForget(NetResult.DeserializationFailed);
            return;
        }

        transmissionContext.Return();

        _ = Task.Run(() =>
        {
            var previousContext = TransmissionContext.AsyncLocal.Value;
            TransmissionContext.AsyncLocal.Value = transmissionContext;
            try
            {
                var r = this.RespondAsync(t);
                if (!r.IsSuccessAndValid)
                {// Checking only Value would send default(TReceive) as a success for a failed struct result.
                    transmissionContext.SendResultAndForget(r.Result);
                }
                else
                {
                    var result = transmissionContext.SendAndForget(r.Value, this.DataId);
                    if (result != NetResult.Success)
                    {// For example, BlockSizeLimit: report it instead of leaving the client to time out.
                        transmissionContext.SendResultAndForget(result);
                    }
                }
            }
            catch
            {// Unlike SyncResponder, this runs outside InvokeSync's exception handling; reply instead of leaving the client to time out.
                transmissionContext.SendResultAndForget(NetResult.UnknownError);
            }
            finally
            {
                TransmissionContext.AsyncLocal.Value = previousContext;
            }
        });
    }

    /// <summary>
    /// Gets the connection of the current request.
    /// </summary>
    protected ServerConnection ServerConnection => TransmissionContext.Current.ServerConnection;
}
