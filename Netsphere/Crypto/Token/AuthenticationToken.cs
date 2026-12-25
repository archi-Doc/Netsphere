// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics.CodeAnalysis;
using Netsphere.Misc;
using Tinyhand.IO;

#pragma warning disable SA1202 // Elements should be ordered by access

namespace Netsphere.Crypto;

/// <summary>
/// Proves the identity of a client. The client signs it for a single connection, so it cannot be used on another one.
/// </summary>
/// <example>
/// <code>
/// // Client
/// var token = AuthenticationToken.CreateAndSign(signatureSeedKey, connection);
/// var result = await connection.SetAuthenticationToken(token);
///
/// // Service method
/// if (!TransmissionContext.Current.AuthenticationTokenEquals(authorizedPublicKey))
/// {
///     return NetResult.NotAuthenticated;
/// }
/// </code>
/// </example>
[TinyhandObject]
public sealed partial class AuthenticationToken : ISignAndVerify, IEquatable<AuthenticationToken>, IStringConvertible<AuthenticationToken>
{
    private const char Identifier = 'A';

    static AuthenticationToken()
    {
        var token = new AuthenticationToken();
        token.PublicKey = MaxHelper.SignaturePublicKey;
        token.Signature = MaxHelper.Signature;
        token.SignedMics = MaxHelper.Int64;
        token.Salt = MaxHelper.UInt64;
        MaxStringLength = TokenHelper.CalculateMaxStringLength(token);
    }

    /// <summary>
    /// Creates a token for <see cref="ClientConnection.SetAuthenticationToken(AuthenticationToken)"/>.
    /// </summary>
    /// <param name="seedKey">The secret key of the user.</param>
    /// <param name="connection">The connection that sends the token. The token is not valid on other connections, and not in the other direction of a bidirectional connection.</param>
    /// <returns>The signed token.</returns>
    public static AuthenticationToken CreateAndSign(SeedKey seedKey, Connection connection)
    {
        var token = new AuthenticationToken();
        NetHelper.Sign(seedKey, token, connection);
        return token;
    }

    private AuthenticationToken()
    {
    }

    /// <summary>
    /// Gets the maximum length of the text form.
    /// </summary>
    public static int MaxStringLength { get; }

    #region FieldAndProperty

    /// <inheritdoc/>
    [Key(0)]
    public SignaturePublicKey PublicKey { get; set; }

    /// <inheritdoc/>
    [Key(1, Level = TinyhandWriter.DefaultSignatureLevel + 1)]
    public byte[] Signature { get; set; } = Array.Empty<byte>();

    /// <inheritdoc/>
    [Key(2)]
    public long SignedMics { get; set; }

    /// <inheritdoc/>
    [Key(3)]
    public ulong Salt { get; set; }

    #endregion

    /// <summary>
    /// Parses the text form of a token.
    /// </summary>
    /// <param name="source">The text.</param>
    /// <param name="instance">The token.</param>
    /// <param name="charsRead">The number of characters that were read.</param>
    /// <param name="conversionOptions">Not used.</param>
    /// <returns><see langword="true"/> if the text is valid. The signature is not verified.</returns>
    public static bool TryParse(ReadOnlySpan<char> source, [MaybeNullWhen(false)] out AuthenticationToken instance, out int charsRead, IConversionOptions? conversionOptions = default)
        => TokenHelper.TryParse(Identifier, source, out instance, out charsRead, conversionOptions);

    /// <summary>
    /// Determines whether the token was signed. The signature is not verified; use <see cref="NetHelper.ValidateAndVerify{T}(T, Connection)"/>.
    /// </summary>
    /// <returns><see langword="true"/> if the time of signing is set.</returns>
    public bool Validate()
    {
        if (this.SignedMics == 0)
        {
            return false;
        }

        return true;
    }

    /// <inheritdoc/>
    public bool Equals(AuthenticationToken? other)
    {
        if (other == null)
        {
            return false;
        }

        return this.PublicKey.Equals(other.PublicKey) &&
            this.Signature.SequenceEqual(other.Signature) &&
            this.SignedMics == other.SignedMics &&
            this.Salt == other.Salt;
    }

    /// <summary>
    /// Gets the text form.
    /// </summary>
    /// <returns>The text form.</returns>
    public override string ToString()
        => TokenHelper.ToBase64(this, Identifier);

    /// <summary>
    /// Gets the length of the text form, which is not known in advance.
    /// </summary>
    /// <returns><c>-1</c>.</returns>
    public int GetStringLength()
        => -1;

    /// <summary>
    /// Writes the text form.
    /// </summary>
    /// <param name="destination">The destination.</param>
    /// <param name="charsWritten">The number of characters written.</param>
    /// <param name="conversionOptions">Not used.</param>
    /// <returns><see langword="false"/> if the destination is too short.</returns>
    public bool TryFormat(Span<char> destination, out int charsWritten, IConversionOptions? conversionOptions = default)
        => TokenHelper.TryFormat(this, Identifier, destination, out charsWritten, conversionOptions);
}
