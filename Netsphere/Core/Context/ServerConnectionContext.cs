// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere.Core;
using Netsphere.Crypto;
using Netsphere.Relay;
using Netsphere.Service;

#pragma warning disable SA1202

namespace Netsphere;

internal class ExampleConnectionContext : ServerConnectionContext
{
    public ExampleConnectionContext(ServerConnection serverConnection)
        : base(serverConnection)
    {
    }

    /*public override bool RespondUpdateAgreement(CertificateToken<ConnectionAgreement> token)
    {// Accept all agreement.
        if (!this.ServerConnection.ValidateAndVerifyWithSalt(token))
        {
            return false;
        }

        return true;
    }

    public override bool RespondConnectBidirectionally(CertificateToken<ConnectionAgreement>? token)
    {// Enable bidirectional connection.
        if (token is null ||
            !this.ServerConnection.ValidateAndVerifyWithSalt(token))
        {
            return false;
        }

        return true;
    }*/
}

/// <summary>
/// Holds the enabled services, the service objects, and the authentication token of a server connection.
/// </summary>
/// <remarks>
/// Get it from <see cref="ServerConnection.GetContext()"/>. Derive from this class to keep application data for each connection, and pass its factory to <see cref="NetUnit.Product.Run"/>.<br/>
/// The transport does not detect a datagram that is repeated or sent back to its sender (see <see cref="Connection"/>): once the server has forgotten the id of a request, a copy of the request can be executed again with the services and the authentication token of this context. Methods that change state should be idempotent or carry their own nonce.<br/>
/// On a bidirectional connection, do not enable a service that this node itself calls on that connection, for example in the context of the opposite side (<see cref="ClientConnection.PrepareBidirectionalConnection"/>).
/// </remarks>
/// <example>
/// <code>
/// // Allows the client to call another service after it has authenticated.
/// var context = TransmissionContext.Current.ServerConnection.GetContext();
/// if (context.AuthenticationToken is { } token &amp;&amp; token.PublicKey.Equals(administratorKey))
/// {
///     context.EnableNetService&lt;IAdministratorService&gt;();
/// }
/// </code>
/// </example>
public class ServerConnectionContext
{
    #region FieldAndProperty

    /// <summary>
    /// Gets the provider that creates service objects.
    /// </summary>
    public IServiceProvider ServiceProvider { get; }

    /// <summary>
    /// Gets the terminal that received the connection.
    /// </summary>
    public NetTerminal NetTerminal { get; }

    /// <summary>
    /// Gets the connection of this context.
    /// </summary>
    public ServerConnection ServerConnection { get; }

    /// <summary>
    /// Gets the verified authentication token of the client, or <see langword="null"/> if it has not authenticated.
    /// </summary>
    public AuthenticationToken? AuthenticationToken => Volatile.Read(ref this.authenticationToken);

    private AuthenticationToken? authenticationToken;

    // private readonly IServiceScope serviceScope;
    private object netServiceSync => this; // ...

    private NetServiceItem[] netServiceItems;

    #endregion

    /// <summary>
    /// Initializes a new instance of the <see cref="ServerConnectionContext"/> class. Derive from this class and set <see cref="NetUnit.NewServerConnectionContext"/> to keep application data for each connection.
    /// </summary>
    /// <param name="serverConnection">The connection. The services enabled in <see cref="NetTerminal.Services"/> at this time are enabled for it.</param>
    public ServerConnectionContext(ServerConnection serverConnection)
    {
        this.ServiceProvider = serverConnection.ConnectionTerminal.ServiceProvider;
        // this.serviceScope = serverConnection.ConnectionTerminal.ServiceProvider.CreateScope();
        this.NetTerminal = serverConnection.ConnectionTerminal.NetTerminal;
        this.ServerConnection = serverConnection;
        if (serverConnection.BidirectionalConnection is null)
        {// Server
            this.netServiceItems = this.NetTerminal.Services.GetServiceArray();
        }
        else
        {// Client (Bidirectional)
            // For security reasons, the client has no NetServices enabled by default. Enable the required services as needed.
            this.netServiceItems = [];
        }
    }

    #region NetService

    /// <summary>
    /// Determines whether this connection may call a service.
    /// </summary>
    /// <typeparam name="TService">The service interface.</typeparam>
    /// <returns><see langword="true"/> if the service is enabled.</returns>
    public bool IsNetServiceEnabled<TService>()
    {
        var serviceId = StaticNetService.GetServiceId<TService>();
        lock (this.netServiceSync)
        {
            foreach (var x in this.netServiceItems)
            {
                if (x.NetServiceInfo.ServiceId == serviceId)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Allows this connection to call a service, for example after the client has authenticated.
    /// </summary>
    /// <typeparam name="TService">The service interface. It must be registered with <see cref="INetsphereUnitContext"/>.</typeparam>
    /// <returns><see langword="true"/> if the service is enabled now or was already enabled; <see langword="false"/> if it is not registered.</returns>
    public bool EnableNetService<TService>()
    {
        if (!this.NetTerminal.Services.TryGetNetServiceInfo(typeof(TService), out var netServiceInfo))
        {// Not found
            return false;
        }

        var serviceId = StaticNetService.GetServiceId<TService>();
        lock (this.netServiceSync)
        {
            foreach (var x in this.netServiceItems)
            {
                if (x.NetServiceInfo.ServiceId == serviceId)
                {// Already enabled
                    return true;
                }
            }

            var newArray = new NetServiceItem[this.netServiceItems.Length + 1];
            Array.Copy(this.netServiceItems, newArray, this.netServiceItems.Length);
            newArray[this.netServiceItems.Length] = new(netServiceInfo);
            this.netServiceItems = newArray;
        }

        return true;
    }

    /// <summary>
    /// Prevents this connection from calling a service and releases its service object. Calls in progress continue.
    /// </summary>
    /// <typeparam name="TService">The service interface.</typeparam>
    /// <returns><see langword="true"/> if the service was enabled.</returns>
    public bool DisableNetService<TService>()
    {
        var serviceId = StaticNetService.GetServiceId<TService>();
        INetObject? netObject = null;
        var found = false;
        lock (this.netServiceSync)
        {
            for (var i = 0; i < this.netServiceItems.Length; i++)
            {
                if (this.netServiceItems[i].NetServiceInfo.ServiceId == serviceId)
                {
                    netObject = this.netServiceItems[i].Instance as INetObject;
                    var newArray = new NetServiceItem[this.netServiceItems.Length - 1];
                    if (i > 0)
                    {
                        Array.Copy(this.netServiceItems, newArray, i);
                    }

                    if (i < this.netServiceItems.Length - 1)
                    {
                        Array.Copy(this.netServiceItems, i + 1, newArray, i, this.netServiceItems.Length - i - 1);
                    }

                    this.netServiceItems = newArray;
                    found = true;
                    break;
                }
            }
        }

        // Notify after removal and outside the lock, so that a throwing handler cannot leave the service enabled.
        netObject?.OnConnectionClosed();
        return found;
    }

    /// <summary>
    /// Gets the service object of this connection, creating it if necessary.
    /// </summary>
    /// <typeparam name="TService">The service interface.</typeparam>
    /// <returns>The object that also handles the calls of the client, or <see langword="null"/> if the service is not enabled.</returns>
    public TService? GetOrCreateNetService<TService>()
        where TService : class
    {
        var serviceId = StaticNetService.GetServiceId<TService>();
        lock (this.netServiceSync)
        {
            for (var i = 0; i < this.netServiceItems.Length; i++)
            {
                if (this.netServiceItems[i].NetServiceInfo.ServiceId == serviceId)
                {// Found
                    ref var item = ref this.netServiceItems[i];
                    if (item.Instance is null)
                    {
                        var instance = this.ServiceProvider?.GetService(item.NetServiceInfo.ServiceType);
                        instance ??= item.NetServiceInfo.NetObjectInfo.ObjectFactory?.Invoke();
                        item.Instance = instance;
                    }

                    return (TService?)item.Instance;
                }
            }
        }

        return default;
    }

    #endregion

    /*public virtual bool RespondUpdateAgreement(CertificateToken<ConnectionAgreement> token)
        => false;

    public virtual bool RespondConnectBidirectionally(CertificateToken<ConnectionAgreement>? token)
        => false;*/

    /*public NetResult Authenticate(AuthenticationToken authenticationToken, SignaturePublicKey publicKey)
    {
        if (!authenticationToken.PublicKey.Equals(publicKey))
        {
            return NetResult.NotAuthenticated;
        }

        return this.Authenticate(authenticationToken);
    }

    public NetResult Authenticate(AuthenticationToken authenticationToken)
    {
        if (this.ServerConnection.ValidateAndVerifyWithSalt(authenticationToken))
        {
            this.AuthenticationToken = authenticationToken;
            return NetResult.Success;
        }
        else
        {
            return NetResult.NotAuthenticated;
        }
    }*/

    /*public bool TryGetAuthenticationToken([MaybeNullWhen(false)] out AuthenticationToken authenticationToken)
    {
        authenticationToken = this.AuthenticationToken;
        return authenticationToken is not null;
    }*/

    internal void InvokeStream(ReceiveTransmission receiveTransmission, ulong dataId, long maxStreamLength)
    {
        var transmissionContext = new TransmissionContext(this.ServerConnection, receiveTransmission.TransmissionId, 1, dataId, default);
        if (!transmissionContext.CreateReceiveStream(receiveTransmission, maxStreamLength))
        {
            transmissionContext.ReturnAndDisposeStream();
            receiveTransmission.Dispose();
            return;
        }

        // Invoke
        Task.Run(async () =>
        {
            TransmissionContext.AsyncLocal.Value = transmissionContext;
            try
            {
                // Get ServiceMethod
                (var serviceMethod, var agentInstance) = this.TryGetServiceMethod(dataId);
                if (serviceMethod is null)
                {
                    transmissionContext.SendResultAndForget(NetResult.NoNetService);
                    return;
                }

                await serviceMethod.Invoke(agentInstance, transmissionContext).ConfigureAwait(false);
                try
                {
                    if (!transmissionContext.IsSent)
                    {
                        transmissionContext.CheckReceiveStream();
                        var result = transmissionContext.Result;
                        if (result == NetResult.Success)
                        {// Success
                            transmissionContext.SendAndForgetOrResult(transmissionContext.RentMemory, result);
                        }
                        else
                        {// Failure
                            transmissionContext.SendAndForget(BytePool.RentedMemory.Empty, (ulong)result);
                        }
                    }
                }
                catch
                {
                }
            }
            catch
            {// Unknown exception
                transmissionContext.SendAndForget(BytePool.RentedMemory.Empty, (ulong)NetResult.UnknownError);
            }
            finally
            {
                transmissionContext.ReturnAndDisposeStream();
            }
        });
    }

    internal void InvokeSync(TransmissionContext transmissionContext)
    {// transmissionContext.Return();
        if (transmissionContext.DataKind == 0)
        {// Block (Responder)
            if (transmissionContext.DataId == ConnectionAgreement.AuthenticationTokenId)
            {// SetAuthenticationToken
                this.SetAuthenticationToken(transmissionContext);
            }
            else if (transmissionContext.DataId == SetupRelayBlock.DataId)
            {// SetupRelay
                this.NetTerminal.RelayAgent.ProcessSetupRelay(transmissionContext);
            }
            else if (this.NetTerminal.Responders.TryGet(transmissionContext.DataId, out var responder))
            {// Other responders
                try
                {
                    responder.Respond(transmissionContext);
                }
                catch
                {
                    transmissionContext.ReturnAndDisposeStream();
                    transmissionContext.SendResultAndForget(NetResult.UnknownError);
                }
            }
            else
            {
                transmissionContext.ReturnAndDisposeStream();
                return;
            }

            /*else if (transmissionContext.DataId == CreateRelayBlock.DataId)
            {
                this.NetTerminal.RelayControl.ProcessCreateRelay(transmissionContext);
            }
            else if (transmissionContext.DataId == ConnectionAgreement.UpdateId)
            {
                this.UpdateAgreement(transmissionContext);
            }
            else if (transmissionContext.DataId == ConnectionAgreement.BidirectionalId)
            {
                this.ConnectBidirectionally(transmissionContext);
            }*/
        }
        else if (transmissionContext.DataKind == 1)
        {// RPC
            ThreadPool.UnsafeQueueUserWorkItem(static x => _ = x.ServerConnection.GetContext().InvokeRPC(x), transmissionContext, false);
            return;
        }
        else
        {
            transmissionContext.ReturnAndDisposeStream();
        }

        /*if (!this.InvokeCustom(transmissionContext))
        {
            transmissionContext.Return();
        }*/
    }

    internal async Task InvokeRPC(TransmissionContext transmissionContext)
    {
        // Invoke
        TransmissionContext.AsyncLocal.Value = transmissionContext;
        try
        {
            // Get ServiceMethod
            (var serviceMethod, var agentInstance) = this.TryGetServiceMethod(transmissionContext.DataId);
            if (serviceMethod is null)
            {
                transmissionContext.SendAndForget(BytePool.RentedMemory.Empty, (ulong)NetResult.NoNetService);
                return;
            }

            await serviceMethod.Invoke(agentInstance, transmissionContext).ConfigureAwait(false);
            try
            {
                if (transmissionContext.ServerConnection.IsClosedOrDisposed)
                {
                }
                else if (!transmissionContext.IsSent)
                {
                    transmissionContext.CheckReceiveStream();
                    if (transmissionContext.IsRequestMemory)
                    {// A filter did not call the method. The request must not be sent back as the response.
                        transmissionContext.Return();
                    }

                    if (transmissionContext.RentMemory.IsEmpty)
                    {
                        transmissionContext.SendResultAndForget(transmissionContext.Result);
                    }
                    else
                    {
                        transmissionContext.SendAndForgetOrResult(transmissionContext.RentMemory, transmissionContext.Result);
                    }

                    /*var result = transmissionContext.Result;
                    if (result == NetResult.Success)
                    {// Success
                        transmissionContext.SendAndForget(transmissionContext.RentMemory, (ulong)result);
                    }
                    else
                    {// Failure
                        transmissionContext.SendResultAndForget(result);
                    }*/
                }
            }
            catch
            {
            }
        }
        catch
        {// Unknown exception
            transmissionContext.SendResultAndForget(NetResult.UnknownError);
        }
        finally
        {
            transmissionContext.ReturnAndDisposeStream();
        }
    }

    private void SetAuthenticationToken(TransmissionContext transmissionContext)
    {
        if (!TinyhandSerializer.TryDeserialize<AuthenticationToken>(transmissionContext.RentMemory.Memory.Span, out var token))
        {// Reply, so that the client does not wait until its timeout.
            transmissionContext.Return();
            transmissionContext.SendResultAndForget(NetResult.InvalidData);
            return;
        }

        transmissionContext.Return();

        _ = Task.Run(() =>
        {
            var result = NetResult.InvalidData;
            if (this.ServerConnection.ValidateAndVerifyWithSalt(token))
            {
                var previous = Interlocked.CompareExchange(ref this.authenticationToken, token, null);
                result = previous is null || previous.PublicKey.Equals(token.PublicKey) ? NetResult.Success : NetResult.InvalidOperation;
            }

            transmissionContext.SendAndForget(result, ConnectionAgreement.AuthenticationTokenId);
        });
    }

    /*private void UpdateAgreement(TransmissionContext transmissionContext)
    {
        if (!TinyhandSerializer.TryDeserialize<CertificateToken<ConnectionAgreement>>(transmissionContext.Owner.Memory.Span, out var token))
        {
            transmissionContext.Return();
            return;
        }

        transmissionContext.Return();

        _ = Task.Run(() =>
        {
            var result = this.RespondUpdateAgreement(token);
            if (result)
            {
                this.ServerConnection.Agreement.AcceptAll(token.Target);
                this.ServerConnection.ApplyAgreement();
            }

            transmissionContext.SendAndForget(result, ConnectionAgreement.UpdateId);
        });
    }

    private void ConnectBidirectionally(TransmissionContext transmissionContext)
    {
        TinyhandSerializer.TryDeserialize<CertificateToken<ConnectionAgreement>>(transmissionContext.Owner.Memory.Span, out var token);
        transmissionContext.Return();

        _ = Task.Run(() =>
        {
            var result = this.RespondConnectBidirectionally(token);
            if (result)
            {
                this.ServerConnection.Agreement.EnableBidirectionalConnection = true;
            }

            transmissionContext.SendAndForget(result, ConnectionAgreement.BidirectionalId);
        });
    }*/

    private (ServiceMethod? ServiceMethod, object AgentInstance) TryGetServiceMethod(ulong dataId)
    {
        var serviceId = unchecked((uint)(dataId >> 32));
        lock (this.netServiceSync)
        {
            for (var i = 0; i < this.netServiceItems.Length; i++)
            {
                if (this.netServiceItems[i].NetServiceInfo.ServiceId == serviceId)
                {// Found
                    ref var item = ref this.netServiceItems[i];
                    if (!item.NetServiceInfo.NetObjectInfo.TryGetMethod(dataId, out var serviceMethod))
                    {// No method
                        return default;
                    }

                    if (item.Instance is null)
                    {
                        var instance = this.ServiceProvider?.GetService(item.NetServiceInfo.ServiceType);
                        instance ??= item.NetServiceInfo.NetObjectInfo.ObjectFactory?.Invoke();
                        if (instance is null)
                        {// No instance
                            return default;
                        }

                        item.Instance = instance;
                    }

                    return (serviceMethod, item.Instance);
                }
            }
        }

        // Not found
        return default;
    }

    internal void DisposeActual()
    {
        NetServiceItem[] items;
        lock (this.netServiceSync)
        {// Detach the array instead of clearing it in place, since a concurrent dispatch may be reading it.
            items = this.netServiceItems;
            this.netServiceItems = [];
        }

        foreach (var x in items)
        {
            if (x.Instance is INetObject netObject)
            {// Disposal runs while the non-reentrant connection lock is held. Run user code outside it, so that it can use the
             // connection terminal and its exceptions cannot interrupt cleanup.
                _ = Task.Run(netObject.OnConnectionClosed);
            }
        }
    }
}
