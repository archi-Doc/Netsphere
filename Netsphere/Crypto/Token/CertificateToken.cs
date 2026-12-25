// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics.CodeAnalysis;
using Netsphere.Misc;
using Tinyhand.IO;

#pragma warning disable SA1202 // Elements should be ordered by access

namespace Netsphere.Crypto;

/// <summary>
/// Combines data with a signature, which proves who signed the data and that it was not changed.
/// </summary>
/// <typeparam name="T">The type of the signed data. It must be serializable by Tinyhand.</typeparam>
/// <remarks>
/// Create it with <see cref="CreateAndSign(T, SeedKey, Connection)"/>. The receiver verifies it with <see cref="Connection.ValidateAndVerifyWithSalt{T}(T)"/>, and checks that <see cref="PublicKey"/> belongs to an authorized signer.
/// </remarks>
[TinyhandObject]
public partial class CertificateToken<T> : ISignAndVerify, IEquatable<CertificateToken<T>>, IStringConvertible<CertificateToken<T>>
    where T : ITinyhandSerializable<T>
{
    private const char Identifier = 'C';

    /// <summary>
    /// Creates a signed token for a connection.
    /// </summary>
    /// <param name="target">The data to sign.</param>
    /// <param name="seedKey">The secret key of the signer.</param>
    /// <param name="connection">The connection that sends the token. The token is not valid on other connections, and not in the other direction of a bidirectional connection.</param>
    /// <returns>The signed token.</returns>
    public static CertificateToken<T> CreateAndSign(T target, SeedKey seedKey, Connection connection)
    {
        var token = new CertificateToken<T>(target);
        NetHelper.Sign(seedKey, token, connection);
        return token;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="CertificateToken{T}"/> class. It is used by the deserializer.
    /// </summary>
    public CertificateToken()
    {
        this.Target = default!;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="CertificateToken{T}"/> class. It is not signed yet. Sign it with <see cref="NetHelper.Sign{T}(SeedKey, T, Connection)"/>.
    /// </summary>
    /// <param name="target">The data to sign.</param>
    public CertificateToken(T target)
    {
        this.Target = target;
    }

    /// <summary>
    /// Gets an estimate of the length of the text form. The actual length depends on the data; see <see cref="GetStringLength"/>.
    /// </summary>
    public static int MaxStringLength => 256;

    #region FieldAndProperty

    /// <summary>
    /// Gets the character that identifies this type of token.
    /// </summary>
    [Key(0)]
    public char TokenIdentifier { get; private set; } = Identifier;

    /// <summary>
    /// Gets or sets the public key of the signer. A valid signature only proves who signed the data, so the receiver must also check that this key is authorized.
    /// </summary>
    [Key(1)]
    public SignaturePublicKey PublicKey { get; set; }

    /// <inheritdoc/>
    [Key(2, Level = TinyhandWriter.DefaultSignatureLevel + 1)]
    public byte[] Signature { get; set; } = Array.Empty<byte>();

    /// <inheritdoc/>
    [Key(3)]
    public long SignedMics { get; set; }

    /// <inheritdoc/>
    [Key(4)]
    public ulong Salt { get; set; }

    /// <summary>
    /// Gets or sets the signed data. Verify the token with <see cref="NetHelper.ValidateAndVerify{T}(T, Connection)"/> before using it.
    /// </summary>
    [Key(5)]
    public T Target { get; set; }

    #endregion

    /// <summary>
    /// Parses the text form of a token.
    /// </summary>
    /// <param name="source">The text.</param>
    /// <param name="token">The token.</param>
    /// <param name="charsRead">The number of characters that were read.</param>
    /// <param name="conversionOptions">Not used.</param>
    /// <returns><see langword="true"/> if the text is valid. The signature is not verified.</returns>
    public static bool TryParse(ReadOnlySpan<char> source, [MaybeNullWhen(false)] out CertificateToken<T> token, out int charsRead, IConversionOptions? conversionOptions = default)
        => TokenHelper.TryParse(Identifier, source, out token, out charsRead, conversionOptions);

    /// <summary>
    /// Determines whether the token was signed. The signature is not verified; use <see cref="NetHelper.ValidateAndVerify{T}(T, Connection)"/>.
    /// </summary>
    /// <returns><see langword="true"/> if the time of signing is set.</returns>
    public bool Validate()
    {
        if (this.TokenIdentifier != Identifier)
        {
            return false;
        }
        else if (this.SignedMics == 0)
        {
            return false;
        }

        return true;
    }

    /// <inheritdoc/>
    public bool Equals(CertificateToken<T>? other)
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
    /// Gets the length of the text form. The token is serialized to calculate it.
    /// </summary>
    /// <returns>The number of characters.</returns>
    public int GetStringLength()
        => TokenHelper.CalculateMaxStringLength(this); // The target has no fixed size, so MaxStringLength is not an upper bound.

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
