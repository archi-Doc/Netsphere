// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere.Crypto;

namespace Netsphere;

/// <summary>
/// The base of all network services. Declare an interface that inherits it, and apply <see cref="NetServiceAttribute"/>.
/// </summary>
/// <remarks>
/// A service method has one of these forms, where the parameters and results are serialized by Tinyhand:
/// <list type="bullet">
/// <item><description><c>Task&lt;NetResultAndValue&lt;T&gt;&gt; Method(...)</c> or <c>Task&lt;NetResult&gt; Method(...)</c>: the caller can detect every failure. Recommended.</description></item>
/// <item><description><c>Task&lt;T?&gt; Method(...)</c>: returns <see langword="default"/> on failure.</description></item>
/// <item><description><c>Task Method(...)</c>: failures are not reported.</description></item>
/// <item><description><c>Task&lt;ReceiveStream?&gt; Method(...)</c>: the server sends a stream.</description></item>
/// <item><description><c>Task&lt;SendStream?&gt; Method(..., long maxLength)</c>: the client sends a stream.</description></item>
/// <item><description><c>Task&lt;SendStreamAndReceive&lt;T&gt;?&gt; Method(..., long maxLength)</c>: the client sends a stream and receives a response.</description></item>
/// <item><description><c>void Method(..., ref ResponseChannel&lt;T&gt; channel)</c>: the client receives the response in a callback. The server method is synchronous.</description></item>
/// </list>
/// A <see cref="CancellationToken"/> can be the last parameter of methods that return a task. It stops only the wait of the client; the server method receives <see langword="default"/>.<br/>
/// Parameters of type <see cref="Memory{T}"/> or rented memory are valid only until the server method returns. Such a parameter, or a slice of it, can be returned as the response without acquiring another reference. Any other rented memory that is returned must be an owned reference, which the library releases after sending.
/// </remarks>
public interface INetService
{
}

/// <summary>
/// Lets a client raise the limits of a connection, for example <see cref="ConnectionAgreement.MaxStreamLength"/>, if the server approves.
/// </summary>
/// <remarks>When the method returns <see cref="NetResult.Success"/>, both sides raise their limits to the requested values.</remarks>
public interface INetServiceWithUpdateAgreement : INetService
{
    /// <summary>
    /// Updates the connection agreement using the provided certificate token.
    /// </summary>
    /// <param name="token">A certificate token containing the connection agreement to be updated.</param>
    /// <returns>
    /// A <see cref="Task{NetResult}"/> representing the asynchronous operation result of the agreement update.
    /// </returns>
    Task<NetResult> UpdateAgreement(CertificateToken<ConnectionAgreement> token);
}

/// <summary>
/// Lets a client allow the server to call services of the client, if the server approves.
/// </summary>
/// <remarks>Before calling the method, the client enables its services with the context of <see cref="ClientConnection.PrepareBidirectionalConnection"/>. When the method returns <see cref="NetResult.Success"/>, the server can use <see cref="ServerConnection.PrepareBidirectionalConnection"/>.</remarks>
public interface INetServiceWithConnectBidirectionally : INetService
{
    /// <summary>
    /// Establishes a bidirectional connection using the provided agreement token.<br/>
    /// Returning <see cref="NetResult.Success"/> will enable bidirectional communication between client and server.
    /// </summary>
    /// <param name="token">A certificate token containing the connection agreement, or <c>null</c> if not required.</param>
    /// <returns>A <see cref="Task{NetResult}"/> representing the result of the connection attempt.</returns>
    Task<NetResult> ConnectBidirectionally(CertificateToken<ConnectionAgreement>? token);
}

/// <summary>
/// Declares a method that authenticates a client. The service implements the policy.
/// </summary>
/// <remarks>If it is sufficient to compare the public key in service methods, use <see cref="ClientConnection.SetAuthenticationToken"/>, which requires no service.</remarks>
public interface INetServiceWithAuthenticate : INetService
{
    /// <summary>
    /// Authenticates the user with the provided token.
    /// </summary>
    /// <param name="token">The authentication token.</param>
    /// <returns>The result of the authentication.</returns>
    Task<NetResult> Authenticate(AuthenticationToken token);
}
