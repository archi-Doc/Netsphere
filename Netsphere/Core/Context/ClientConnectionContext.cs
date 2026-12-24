// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere.Crypto;

namespace Netsphere;

/// <summary>
/// Holds the authentication token and application data of a client connection. Derive from this class to add data, and set <see cref="NetBase.NewClientConnectionContext"/>.
/// </summary>
public class ClientConnectionContext
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ClientConnectionContext"/> class. Derive from this class and set <see cref="NetUnit.NewClientConnectionContext"/> to keep application data for each connection.
    /// </summary>
    /// <param name="clientConnection">The connection.</param>
    public ClientConnectionContext(ClientConnection clientConnection)
    {
        this.Connection = clientConnection;
    }

    /// <summary>
    /// Gets the connection of this context.
    /// </summary>
    public ClientConnection Connection { get; }

    /// <summary>
    /// Gets the token accepted by <see cref="ClientConnection.SetAuthenticationToken(AuthenticationToken)"/>, or <see langword="null"/>.
    /// </summary>
    public AuthenticationToken? AuthenticationToken
    {
        get => this.authenticationToken;
        internal set => this.authenticationToken = value;
    }

    private volatile AuthenticationToken? authenticationToken;

    /// <summary>
    /// Gets a value indicating whether the server has accepted an authentication token.
    /// </summary>
    public bool IsAuthenticationTokenSet
        => this.AuthenticationToken is not null;

    /// <summary>
    /// Determines whether the accepted token belongs to a public key.
    /// </summary>
    /// <param name="publicKey">The expected public key.</param>
    /// <returns><see langword="true"/> if a token was accepted and has this public key.</returns>
    public bool AuthenticationTokenEquals(SignaturePublicKey publicKey)
    {
        if (this.AuthenticationToken is { } token &&
            token.PublicKey.Equals(publicKey))
        {
            return true;
        }

        return false;
    }
}
