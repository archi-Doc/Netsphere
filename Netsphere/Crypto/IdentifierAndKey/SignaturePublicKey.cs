// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

#pragma warning disable SA1202

namespace Netsphere.Crypto;

/// <summary>
/// Represents the public key that verifies signatures, for example to identify an authenticated client. Text form: <c>(s!...)</c>.
/// </summary>
[TinyhandObject]
[StructLayout(LayoutKind.Explicit)]
public readonly partial struct SignaturePublicKey : IValidatable, IEquatable<SignaturePublicKey>, IStringConvertible<SignaturePublicKey>
{
    // (s:key)

    /// <summary>
    /// The character that identifies signature keys in the text form.
    /// </summary>
    public const char Identifier = 's';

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
    /// <param name="source">The text, for example <c>(s!...)</c> or <c>(s:...)</c>, or an alias.</param>
    /// <param name="publicKey">The public key.</param>
    /// <param name="charsRead">The number of characters that were read.</param>
    /// <param name="conversionOptions">An <see cref="Alias"/> to accept aliases, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> if the text is valid.</returns>
    public static bool TryParse(ReadOnlySpan<char> source, [MaybeNullWhen(false)] out SignaturePublicKey publicKey, out int charsRead, IConversionOptions? conversionOptions = default)
    {
        Span<byte> keyAndChecksum = stackalloc byte[SeedKeyHelper.PublicKeyAndChecksumSize];
        if (SeedKeyHelper.TryParsePublicKey(KeyOrientation.Signature, source, keyAndChecksum, out charsRead))
        {
            publicKey = new(keyAndChecksum);
            return true;
        }
        else if (charsRead > 0 && conversionOptions?.GetOption<Alias>() is { } aliasOption && aliasOption.TryGetPublicKeyFromAlias(source.Slice(0, charsRead), out publicKey))
        {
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
    {
        /*if (Alias.TryGetAliasFromPublicKey(this, out var alias))
        {
            return alias.Length;
        }
        else*/
        {
            return SeedKeyHelper.PublicKeyLengthInBase64;
        }
    }

    /// <summary>
    /// Writes the Base64 part of the text form, without the prefix and the brackets.
    /// </summary>
    /// <param name="destination">The destination.</param>
    /// <param name="written">The number of characters written.</param>
    /// <param name="conversionOptions">An <see cref="Alias"/> to write the alias instead if there is one, or <see langword="null"/>.</param>
    /// <returns><see langword="false"/> if the destination is too short.</returns>
    public bool TryFormatWithoutBracket(Span<char> destination, out int written, IConversionOptions? conversionOptions = default)
    {
        if (conversionOptions?.GetOption<Alias>() is { } aliasOption && aliasOption.TryGetAliasFromPublicKey(this, out var alias))
        {
            if (destination.Length < alias.Length)
            {
                written = 0;
                return false;
            }

            alias.CopyTo(destination);
            written = alias.Length;
            return true;
        }
        else
        {
            return SeedKeyHelper.TryFormatPublicKeyWithoutBracket(this.AsSpan(), destination, out written);
        }
    }

    /// <summary>
    /// Writes the text form, <c>(s!...)</c>.
    /// </summary>
    /// <param name="destination">The destination.</param>
    /// <param name="charsWritten">The number of characters written.</param>
    /// <param name="conversionOptions">An <see cref="Alias"/> to write the alias instead if there is one, or <see langword="null"/>.</param>
    /// <returns><see langword="false"/> if the destination is too short.</returns>
    public bool TryFormat(Span<char> destination, out int charsWritten, IConversionOptions? conversionOptions = default)
    {
        if (conversionOptions?.GetOption<Alias>() is { } aliasOption && aliasOption.TryGetAliasFromPublicKey(this, out var alias))
        {
            if (destination.Length < alias.Length)
            {
                charsWritten = 0;
                return false;
            }

            alias.CopyTo(destination);
            charsWritten = alias.Length;
            return true;
        }
        else
        {
            return SeedKeyHelper.TryFormatPublicKey(Identifier, this.AsSpan(), destination, out charsWritten);
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SignaturePublicKey"/> struct.
    /// </summary>
    /// <param name="b">The key, at least 32 bytes.</param>
    public SignaturePublicKey(ReadOnlySpan<byte> b)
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
    /// Initializes a new instance of the <see cref="SignaturePublicKey"/> struct.
    /// </summary>
    /// <param name="x0">Bytes 0 to 7 of the key.</param>
    /// <param name="x1">Bytes 8 to 15 of the key.</param>
    /// <param name="x2">Bytes 16 to 23 of the key.</param>
    /// <param name="x3">Bytes 24 to 31 of the key.</param>
    public SignaturePublicKey(ulong x0, ulong x1, ulong x2, ulong x3)
    {
        this.x0 = x0;
        this.x1 = x1;
        this.x2 = x2;
        this.x3 = x3;
    }

    /// <summary>
    /// Converts this key to the encryption public key of the same <see cref="SeedKey"/>.
    /// </summary>
    /// <returns>The encryption public key.</returns>
    public EncryptionPublicKey ConvertToEncryptionPublicKey()
    {
        var key = default(EncryptionPublicKey);
        CryptoDual.ConvertSignPublicKeyToBox(this.AsSpan(), key.UnsafeAsSpan());
        return key;
    }

    /// <inheritdoc/>
    public bool Equals(SignaturePublicKey other)
        => this.x0 == other.x0 && this.x1 == other.x1 && this.x2 == other.x2 && this.x3 == other.x3;

    /// <summary>
    /// Determines whether two public keys are equal.
    /// </summary>
    /// <param name="other">The public key to compare.</param>
    /// <returns><see langword="true"/> if both are equal.</returns>
    public bool Equals(ref SignaturePublicKey other)
        => this.x0 == other.x0 && this.x1 == other.x1 && this.x2 == other.x2 && this.x3 == other.x3;

    /// <summary>
    /// Verifies a signature created by <see cref="SeedKey.Sign"/>.
    /// </summary>
    /// <param name="data">The signed data.</param>
    /// <param name="signature">The signature.</param>
    /// <returns><see langword="true"/> if the owner of this key signed the data.</returns>
    public bool Verify(ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        if (signature.Length != SeedKeyHelper.SignatureSize)
        {
            return false;
        }

        return CryptoSign.Verify(data, this.AsSpan(), signature);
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
    /// Gets the text form, <c>(s!...)</c>, which <see cref="TryParse"/> can read.
    /// </summary>
    /// <returns>The text form.</returns>
    public override string ToString()
        => this.ToString(default);

    /// <summary>
    /// Gets the text form or the alias.
    /// </summary>
    /// <param name="conversionOptions">An <see cref="Alias"/> to get the alias if there is one, or <see langword="null"/>.</param>
    /// <returns>The text form.</returns>
    public string ToString(IConversionOptions? conversionOptions)
    {
        Span<char> s = stackalloc char[SeedKeyHelper.PublicKeyLengthInBase64];
        this.TryFormat(s, out var written, conversionOptions);
        return s.Slice(0, written).ToString();
    }

    #endregion
}
