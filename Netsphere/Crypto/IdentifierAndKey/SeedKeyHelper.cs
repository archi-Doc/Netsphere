// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Netsphere.Crypto;

#pragma warning disable SA1204
#pragma warning disable SA1401

/// <summary>
/// Provides key-format constants, checksums, parsing, and serialization helpers.
/// </summary>
public static class SeedKeyHelper
{
    /// <summary>
    /// The size of a seed in bytes.
    /// </summary>
    public const int SeedSize = 32;

    /// <summary>
    /// The size of a public key in bytes.
    /// </summary>
    public const int PublicKeySize = 32;

    /// <summary>
    /// The size of a signature in bytes.
    /// </summary>
    public const int SignatureSize = CryptoSign.SignatureSize;

    /// <summary>
    /// The size of the checksum in text forms, in bytes.
    /// </summary>
    public const int ChecksumSize = 4;

    /// <summary>
    /// The size of a seed with its checksum in bytes.
    /// </summary>
    public const int SeedAndChecksumSize = SeedSize + ChecksumSize;

    /// <summary>
    /// The size of a public key with its checksum in bytes.
    /// </summary>
    public const int PublicKeyAndChecksumSize = PublicKeySize + ChecksumSize;

    /// <summary>
    /// The first character of a public key in the text form.
    /// </summary>
    public const char PublicKeyOpenBracket = '(';

    /// <summary>
    /// A character between the purpose and the key that is accepted instead of <see cref="PublicKeySeparator2"/> when a key is read.
    /// </summary>
    public const char PublicKeySeparator = ':';

    /// <summary>
    /// The character between the purpose and the key.
    /// </summary>
    public const char PublicKeySeparator2 = '!';

    /// <summary>
    /// The last character of a public key in the text form.
    /// </summary>
    public const char PublicKeyCloseBracket = ')';

    /// <summary>
    /// A character that ends an identifier or an alias.
    /// </summary>
    public const char Separator1 = '#';

    /// <summary>
    /// A character that ends an identifier or an alias.
    /// </summary>
    public const char Separator2 = '/';

    /// <summary>
    /// A character that ends an identifier or an alias.
    /// </summary>
    public const char Separator3 = '+';

    /// <summary>
    /// The text form of an invalid key without brackets.
    /// </summary>
    public const char InvalidKey = '*'; // '0'

    /// <summary>
    /// Gets the characters that enclose a seed in the text form.
    /// </summary>
    public static ReadOnlySpan<char> PrivateKeyBracket => "!!!";

    /// <summary>
    /// Gets the text form of an invalid public key.
    /// </summary>
    public static ReadOnlySpan<char> InvalidPublicKeySpan => "(*)"; // (0)

    /// <summary>
    /// The length of a seed in the text form, <c>!!!...!!!</c>.
    /// </summary>
    public static readonly int SeedLengthInBase64; // !!!seed and checksum!!!

    /// <summary>
    /// The length of a public key without the prefix and the brackets.
    /// </summary>
    public static readonly int RawPublicKeyLengthInBase64; // key and checksum

    /// <summary>
    /// The length of a public key in the text form, <c>(s!...)</c>.
    /// </summary>
    public static readonly int PublicKeyLengthInBase64; // (s:key and checksum)

    /// <summary>
    /// The length of a public key without the purpose, <c>(...)</c>.
    /// </summary>
    public static readonly int PublicKeyLengthInBase64B; // (key and checksum)

    /// <summary>
    /// The length of a secret key with its public key, <c>!!!...!!!(s!...)</c>.
    /// </summary>
    public static readonly int MaxPrivateKeyLengthInBase64; // !!!seed and checksum!!!(s:key and checksum)

    static SeedKeyHelper()
    {
        SeedLengthInBase64 = FastBase64Url.GetEncodedLength(SeedSize + ChecksumSize) + 6; // "!!!!!!"
        RawPublicKeyLengthInBase64 = FastBase64Url.GetEncodedLength(PublicKeySize + ChecksumSize); // "key"
        PublicKeyLengthInBase64 = RawPublicKeyLengthInBase64 + 4; // "(s:key)"
        PublicKeyLengthInBase64B = RawPublicKeyLengthInBase64 + 2; // "(key)"
        MaxPrivateKeyLengthInBase64 = SeedLengthInBase64 + PublicKeyLengthInBase64; // !!!seed!!!(s:key)

        Debug.Assert(RawPublicKeyLengthInBase64 > Alias.MaxAliasLength);
    }

    /// <summary>
    /// Gets the length of the key, identifier, or alias at the beginning of a text.
    /// </summary>
    /// <param name="source">The text.</param>
    /// <returns>The number of characters.</returns>
    public static int CalculateStringLength(ReadOnlySpan<char> source)
    {// identifier, key, (s:key), (key)
        if (source.Length >= 3)
        {
            if (source[0] == PublicKeyOpenBracket &&
                (source[2] == PublicKeySeparator || source[2] == PublicKeySeparator2))
            {// (s:key) (s!key)
                if (source.Length >= PublicKeyLengthInBase64 &&
                    source[PublicKeyLengthInBase64 - 1] == PublicKeyCloseBracket)
                {
                    return PublicKeyLengthInBase64;
                }
            }
            else if (source[0] == PublicKeyOpenBracket &&
                source[2] != PublicKeySeparator &&
                source[2] != PublicKeySeparator2)
            {// (key)
                if (source.Length >= PublicKeyLengthInBase64B &&
                    source[PublicKeyLengthInBase64B - 1] == PublicKeyCloseBracket)
                {
                    return PublicKeyLengthInBase64B;
                }
            }
        }

        var n = source.IndexOfAny(Separator1, Separator2, Separator3);
        return n == -1 ? source.Length : n;
    }

    /// <summary>
    /// Parses the text form of a public key.
    /// </summary>
    /// <param name="orientation">The expected purpose.</param>
    /// <param name="source">The text.</param>
    /// <param name="keyAndChecksum">The destination (<see cref="PublicKeyAndChecksumSize"/> bytes).</param>
    /// <param name="read">The number of characters that were read.</param>
    /// <returns><see langword="true"/> if the text is valid.</returns>
    public static bool TryParsePublicKey(KeyOrientation orientation, ReadOnlySpan<char> source, Span<byte> keyAndChecksum, out int read)
    {// key, (s:key), (key)
        read = 0;
        if (keyAndChecksum.Length != PublicKeyAndChecksumSize)
        {
            BaseHelper.ThrowSizeMismatchException(nameof(keyAndChecksum), PublicKeySize);
        }

        read = CalculateStringLength(source);
        if (read == PublicKeyLengthInBase64)
        {// (s:key)
            if (IdentifierToOrientation(source[1]) != orientation)
            {
                return false;
            }

            if (FastBase64Url.TryDecode(source.Slice(3, RawPublicKeyLengthInBase64), keyAndChecksum, out _) &&
                ValidateChecksum(keyAndChecksum))
            {
                return true;
            }
        }
        else if (read == PublicKeyLengthInBase64B)
        {// (key)
            if (FastBase64Url.TryDecode(source.Slice(1, RawPublicKeyLengthInBase64), keyAndChecksum, out _) &&
                ValidateChecksum(keyAndChecksum))
            {
                return true;
            }
        }
        else if (read == RawPublicKeyLengthInBase64)
        {// key
            if (FastBase64Url.TryDecode(source.Slice(0, RawPublicKeyLengthInBase64), keyAndChecksum, out _) &&
                ValidateChecksum(keyAndChecksum))
            {
                return true;
            }
        }
        else if ((read == 3 && source.Slice(0, 3).SequenceEqual(InvalidPublicKeySpan)) ||
            (read == 1 && source[0] == InvalidKey))
        {
            keyAndChecksum.Clear();
            return true;
        }

        return false;
    }

    /// <summary>
    /// Converts the character in the text form to the purpose of a key.
    /// </summary>
    /// <param name="identifier">The character.</param>
    /// <returns>The purpose, or <see cref="KeyOrientation.NotSpecified"/> for other characters.</returns>
    public static KeyOrientation IdentifierToOrientation(char identifier)
        => identifier switch
        {
            EncryptionPublicKey.Identifier => KeyOrientation.Encryption,
            SignaturePublicKey.Identifier => KeyOrientation.Signature,
            _ => KeyOrientation.NotSpecified,
        };

    /// <summary>
    /// Converts the purpose of a key to the character in the text form.
    /// </summary>
    /// <param name="keyOrientation">The purpose.</param>
    /// <returns>The character, or zero if the purpose is not specified.</returns>
    public static char OrientationToIdentifier(KeyOrientation keyOrientation)
        => keyOrientation switch
        {
            KeyOrientation.Encryption => EncryptionPublicKey.Identifier,
            KeyOrientation.Signature => SignaturePublicKey.Identifier,
            _ => (char)0,
        };

    internal static void SetChecksum(Span<byte> span)
    {
        if (span.Length < ChecksumSize)
        {
            throw new ArgumentOutOfRangeException();
        }

        var checksum = (uint)XxHash3.Hash64(span.Slice(0, span.Length - ChecksumSize));
        MemoryMarshal.Write(span.Slice(span.Length - ChecksumSize), checksum);
    }

    internal static bool ValidateChecksum(Span<byte> span)
    {
        if (span.Length < ChecksumSize)
        {
            throw new ArgumentOutOfRangeException();
        }

        var checksum = MemoryMarshal.Read<uint>(span.Slice(span.Length - ChecksumSize));
        return checksum == (uint)XxHash3.Hash64(span.Slice(0, span.Length - ChecksumSize));
    }

    [SkipLocalsInit]
    internal static bool TryFormatPublicKeyWithoutBracket(ReadOnlySpan<byte> publicKey, Span<char> destination, out int written)
    {// key
        if (destination.Length < RawPublicKeyLengthInBase64)
        {
            written = 0;
            return false;
        }

        if (MemoryMarshal.Read<ulong>(publicKey) == 0)
        {
            destination[0] = InvalidKey;
            written = 1;
            return true;
        }

        Span<byte> span = stackalloc byte[PublicKeySize + ChecksumSize];
        publicKey.CopyTo(span);
        SetChecksum(span);
        written = FastBase64Url.Encode(span, destination);
        return true;
    }

    [SkipLocalsInit]
    internal static bool TryFormatPublicKey(char identifier, ReadOnlySpan<byte> publicKey, Span<char> destination, out int written)
    {// (s:key)
        if (destination.Length < PublicKeyLengthInBase64)
        {
            written = 0;
            return false;
        }

        if (MemoryMarshal.Read<ulong>(publicKey) == 0)
        {
            InvalidPublicKeySpan.CopyTo(destination);
            written = InvalidPublicKeySpan.Length;
            return true;
        }

        var b = destination;
        b[0] = PublicKeyOpenBracket;
        b[1] = identifier;
        b[2] = PublicKeySeparator2; // PublicKeySeparator
        b = b.Slice(3);

        Span<byte> span = stackalloc byte[SeedKeyHelper.PublicKeySize + SeedKeyHelper.ChecksumSize];
        publicKey.CopyTo(span);
        SetChecksum(span);
        written = FastBase64Url.Encode(span, b);
        b = b.Slice(written);

        b[0] = SeedKeyHelper.PublicKeyCloseBracket;
        written += 4;

        return true;
    }
}
