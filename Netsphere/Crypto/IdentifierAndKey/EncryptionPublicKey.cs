// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

#pragma warning disable SA1202

namespace Netsphere.Crypto;

/// <summary>
/// Represents the public key of a node. Text form: <c>(e!...)</c>.
/// </summary>
[TinyhandObject]
[StructLayout(LayoutKind.Explicit)]
public readonly partial struct EncryptionPublicKey : IValidatable, IEquatable<EncryptionPublicKey>, IStringConvertible<EncryptionPublicKey>
{
    // (s:key)

    /// <summary>
    /// The character that identifies encryption keys in the text form.
    /// </summary>
    public const char Identifier = 'e';

    #region FieldAndProperty

    [Key(0)]
    [FieldOffset(0)]
    private readonly ulong x0;

    [Key(1)]
    [FieldOffset(8)]
    private readonly ulong x1;

    [Key(2)]
    [FieldOffset(16)]
    private readonly ulong x2;

    [Key(3)]
    [FieldOffset(24)]
    private readonly ulong x3;

    #endregion

    #region TypeSpecific

    /// <summary>
    /// Parses the text form of a public key. The text contains a checksum, so typing errors are detected.
    /// </summary>
    /// <param name="source">The text, for example <c>(e!...)</c> or <c>(e:...)</c>.</param>
    /// <param name="publicKey">The public key.</param>
    /// <param name="charsRead">The number of characters that were read.</param>
    /// <param name="conversionOptions">Not used.</param>
    /// <returns><see langword="true"/> if the text is valid.</returns>
    public static bool TryParse(ReadOnlySpan<char> source, [MaybeNullWhen(false)] out EncryptionPublicKey publicKey, out int charsRead, IConversionOptions? conversionOptions = default)
    {
        Span<byte> keyAndChecksum = stackalloc byte[SeedKeyHelper.PublicKeyAndChecksumSize];
        if (SeedKeyHelper.TryParsePublicKey(KeyOrientation.Encryption, source, keyAndChecksum, out charsRead))
        {
            publicKey = new(keyAndChecksum);
            return true;
        }

        publicKey = default;
        return false;
    }

    /// <summary>
    /// Gets the maximum length of the text form.
    /// </summary>
    public static int MaxStringLength => SeedKeyHelper.PublicKeyLengthInBase64;

    /// <summary>
    /// Gets the length of the text form.
    /// </summary>
    /// <returns>The number of characters.</returns>
    public int GetStringLength()
        => SeedKeyHelper.PublicKeyLengthInBase64;

    /// <summary>
    /// Writes the text form, <c>(e!...)</c>.
    /// </summary>
    /// <param name="destination">The destination.</param>
    /// <param name="charsWritten">The number of characters written.</param>
    /// <param name="conversionOptions">Not used.</param>
    /// <returns><see langword="false"/> if the destination is too short.</returns>
    public bool TryFormat(Span<char> destination, out int charsWritten, IConversionOptions? conversionOptions = default)
        => SeedKeyHelper.TryFormatPublicKey(Identifier, this.AsSpan(), destination, out charsWritten);

    /// <summary>
    /// Writes the Base64 part of the text form, without the prefix and the brackets.
    /// </summary>
    /// <param name="destination">The destination.</param>
    /// <param name="written">The number of characters written.</param>
    /// <returns><see langword="false"/> if the destination is too short.</returns>
    public bool TryFormatWithoutBracket(Span<char> destination, out int written)
        => SeedKeyHelper.TryFormatPublicKeyWithoutBracket(this.AsSpan(), destination, out written);

    /// <summary>
    /// Initializes a new instance of the <see cref="EncryptionPublicKey"/> struct.
    /// </summary>
    /// <param name="b">The key, at least 32 bytes.</param>
    public EncryptionPublicKey(ReadOnlySpan<byte> b)
    {
        if (b.Length < SeedKeyHelper.PublicKeySize)
        {
            throw new ArgumentException($"Length of a byte array must be at least {SeedKeyHelper.PublicKeySize}");
        }

        this.x0 = BitConverter.ToUInt64(b);
        b = b.Slice(sizeof(ulong));
        this.x1 = BitConverter.ToUInt64(b);
        b = b.Slice(sizeof(ulong));
        this.x2 = BitConverter.ToUInt64(b);
        b = b.Slice(sizeof(ulong));
        this.x3 = BitConverter.ToUInt64(b);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="EncryptionPublicKey"/> struct.
    /// </summary>
    /// <param name="x0">Bytes 0 to 7 of the key.</param>
    /// <param name="x1">Bytes 8 to 15 of the key.</param>
    /// <param name="x2">Bytes 16 to 23 of the key.</param>
    /// <param name="x3">Bytes 24 to 31 of the key.</param>
    public EncryptionPublicKey(ulong x0, ulong x1, ulong x2, ulong x3)
    {
        this.x0 = x0;
        this.x1 = x1;
        this.x2 = x2;
        this.x3 = x3;
    }

    /// <summary>
    /// Converts this key to the signature public key of the same <see cref="SeedKey"/>.
    /// </summary>
    /// <returns>The signature public key.</returns>
    public SignaturePublicKey ConvertToSignaturePublicKey()
    {
        var key = default(SignaturePublicKey);
        CryptoDual.ConvertBoxPublicKeyToSign(this.AsSpan(), key.UnsafeAsSpan());
        return key;
    }

    /// <inheritdoc/>
    public bool Equals(EncryptionPublicKey other)
        => this.x0 == other.x0 && this.x1 == other.x1 && this.x2 == other.x2 && this.x3 == other.x3;

    /// <summary>
    /// Encrypts and authenticates data for the owner of this key.
    /// </summary>
    /// <param name="data">The data.</param>
    /// <param name="nonce24">A nonce of 24 bytes, which must be unique for each message.</param>
    /// <param name="secretKey32">The secret key of the sender (32 bytes).</param>
    /// <param name="cipher">The destination, 16 bytes longer than the data.</param>
    /// <returns><see langword="false"/> if a length is not valid.</returns>
    public bool TryEncrypt(ReadOnlySpan<byte> data, ReadOnlySpan<byte> nonce24, ReadOnlySpan<byte> secretKey32, Span<byte> cipher)
    {
        if (nonce24.Length != CryptoBox.NonceSize)
        {
            return false;
        }

        if (secretKey32.Length != CryptoBox.SecretKeySize)
        {
            return false;
        }

        if (cipher.Length != data.Length + CryptoBox.MacSize)
        {
            return false;
        }

        CryptoBox.Encrypt(data, nonce24, secretKey32, this.AsSpan(), cipher);
        return true;
    }

    /// <summary>
    /// Decrypts and verifies data sent by the owner of this key.
    /// </summary>
    /// <param name="cipher">The encrypted data.</param>
    /// <param name="nonce24">The nonce used for the encryption (24 bytes).</param>
    /// <param name="secretKey32">The secret key of the receiver (32 bytes).</param>
    /// <param name="data">The destination, 16 bytes shorter than the encrypted data.</param>
    /// <returns><see langword="false"/> if a length is not valid or the data was changed.</returns>
    public bool TryDecrypt(ReadOnlySpan<byte> cipher, ReadOnlySpan<byte> nonce24, ReadOnlySpan<byte> secretKey32, Span<byte> data)
    {
        if (nonce24.Length != CryptoBox.NonceSize)
        {
            return false;
        }

        if (secretKey32.Length != CryptoBox.SecretKeySize)
        {
            return false;
        }

        if (data.Length != cipher.Length - CryptoBox.MacSize)
        {
            return false;
        }

        return CryptoBox.TryDecrypt(cipher, nonce24, secretKey32, this.AsSpan(), data);
    }

    #endregion

    #region Common

    /// <summary>
    /// Gets a value indicating whether a key is set. The default value is not valid.
    /// </summary>
    public bool IsValid
        => this.x0 != 0;

    /// <inheritdoc/>
    public bool Validate()
        => this.IsValid;

    /// <summary>
    /// Gets the 32 bytes of the key.
    /// </summary>
    /// <returns>A span over this instance, which must not outlive it.</returns>
    [UnscopedRef]
    public ReadOnlySpan<byte> AsSpan()
        => MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref Unsafe.AsRef(in this), 1));

    internal Span<byte> UnsafeAsSpan()
        => MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref Unsafe.AsRef(in this), 1));

    /// <inheritdoc/>
    public override int GetHashCode()
        => (int)this.x0;

    /// <summary>
    /// Gets the text form, <c>(e!...)</c>, which <see cref="TryParse"/> can read.
    /// </summary>
    /// <returns>The text form.</returns>
    public override string ToString()
    {
        Span<char> s = stackalloc char[SeedKeyHelper.PublicKeyLengthInBase64];
        this.TryFormat(s, out var written);
        return s.Slice(0, written).ToString();
    }

    #endregion
}
