// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Netsphere.Crypto;

/// <summary>
/// Represents a 256-bit identifier, for example the hash of an object (<see cref="NetHelper.GetIdentifier{T}(T, int)"/>).
/// </summary>
[TinyhandObject]
public readonly partial struct Identifier : IEquatable<Identifier>, IComparable<Identifier>, IStringConvertible<Identifier>
{
    /// <summary>
    /// The name of this type.
    /// </summary>
    public const string Name = "Identifier";

    /// <summary>
    /// The length in bytes.
    /// </summary>
    public const int Length = 32;

    /// <summary>
    /// An identifier whose value is zero. It is not valid (<see cref="IsValid"/>).
    /// </summary>
    public static readonly Identifier Zero = default;

    /// <summary>
    /// An identifier whose value is one.
    /// </summary>
    public static readonly Identifier One = new(1);

    /// <summary>
    /// An identifier whose value is two.
    /// </summary>
    public static readonly Identifier Two = new(2);

    /// <summary>
    /// An identifier whose value is three.
    /// </summary>
    public static readonly Identifier Three = new(3);

    /// <summary>
    /// Computes the BLAKE3 hash of data.
    /// </summary>
    /// <param name="input">The data to hash. To create an identifier from its own 32 bytes, use the constructor.</param>
    /// <returns>The hash.</returns>
    public static Identifier FromReadOnlySpan(ReadOnlySpan<byte> input)
        => new(Blake3.Get256UInt64(input));

    #region IStringConvertible

    /// <summary>
    /// Parses the text form of an identifier. The text contains a checksum, so typing errors are detected.
    /// </summary>
    /// <param name="source">The text created by <see cref="ToString()"/>, or an alias.</param>
    /// <param name="identifier">The identifier.</param>
    /// <param name="charsRead">The number of characters that were read.</param>
    /// <param name="conversionOptions">An <see cref="Alias"/> to accept aliases, or <see langword="null"/>.</param>
    /// <returns><see langword="true"/> if the text is valid.</returns>
    public static bool TryParse(ReadOnlySpan<char> source, [MaybeNullWhen(false)] out Identifier identifier, out int charsRead, IConversionOptions? conversionOptions = default)
    {// Base64(Length) or Alias(*)
        charsRead = SeedKeyHelper.CalculateStringLength(source);
        if (charsRead == SeedKeyHelper.RawPublicKeyLengthInBase64)
        {// key
            Span<byte> keyAndChecksum = stackalloc byte[SeedKeyHelper.PublicKeyAndChecksumSize];
            if (FastBase64Url.TryDecode(source.Slice(0, SeedKeyHelper.RawPublicKeyLengthInBase64), keyAndChecksum, out _) &&
                    SeedKeyHelper.ValidateChecksum(keyAndChecksum))
            {
                identifier = new(keyAndChecksum);
                return true;
            }
        }
        else if (charsRead > 0 && conversionOptions?.GetOption<Alias>() is { } alias && alias.TryGetIdentifierFromAlias(source.Slice(0, charsRead), out identifier))
        {
            return true;
        }
        else if (charsRead == 1 && source[0] == SeedKeyHelper.InvalidKey)
        {
            identifier = default;
            return true;
        }

        identifier = default;
        return false;
    }

    /// <summary>
    /// Gets the maximum length of the text form.
    /// </summary>
    public static int MaxStringLength => SeedKeyHelper.RawPublicKeyLengthInBase64;

    /// <summary>
    /// Gets the length of the text form.
    /// </summary>
    /// <returns>The number of characters.</returns>
    public int GetStringLength()
    {
        /*if (Alias.TryGetAliasFromIdentifier(this, out var alias))
        {
            return alias.Length;
        }
        else*/
        {
            return SeedKeyHelper.RawPublicKeyLengthInBase64;
        }
    }

    /// <summary>
    /// Writes the text form of the identifier.
    /// </summary>
    /// <param name="destination">The destination.</param>
    /// <param name="charsWritten">The number of characters written.</param>
    /// <param name="conversionOptions">An <see cref="Alias"/> to write the alias instead if there is one, or <see langword="null"/>.</param>
    /// <returns><see langword="false"/> if the destination is too short.</returns>
    public bool TryFormat(Span<char> destination, out int charsWritten, IConversionOptions? conversionOptions = default)
    {
        if (conversionOptions?.GetOption<Alias>() is { } aliasOption && aliasOption.TryGetAliasFromIdentifier(this, out var alias))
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
            return SeedKeyHelper.TryFormatPublicKeyWithoutBracket(this.AsSpan(), destination, out charsWritten);
        }
    }

    #endregion

    /// <summary>
    /// Initializes a new instance of the <see cref="Identifier"/> struct. It has a small value.
    /// </summary>
    /// <param name="id0">The value.</param>
    public Identifier(int id0)
    {
        this.Id0 = (ulong)id0;
        this.Id1 = 0;
        this.Id2 = 0;
        this.Id3 = 0;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="Identifier"/> struct. It has a small value.
    /// </summary>
    /// <param name="id0">The value.</param>
    public Identifier(ulong id0)
    {
        this.Id0 = id0;
        this.Id1 = 0;
        this.Id2 = 0;
        this.Id3 = 0;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="Identifier"/> struct.
    /// </summary>
    /// <param name="id0">Bytes 0 to 7.</param>
    /// <param name="id1">Bytes 8 to 15.</param>
    /// <param name="id2">Bytes 16 to 23.</param>
    /// <param name="id3">Bytes 24 to 31.</param>
    public Identifier(ulong id0, ulong id1, ulong id2, ulong id3)
    {
        this.Id0 = id0;
        this.Id1 = id1;
        this.Id2 = id2;
        this.Id3 = id3;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="Identifier"/> struct.
    /// </summary>
    /// <param name="id">The four parts, for example the result of <see cref="Blake3.Get256UInt64(ReadOnlySpan{byte})"/>.</param>
    public Identifier((ulong Id0, ulong Id1, ulong Id2, ulong Id3) id)
    {
        this.Id0 = id.Id0;
        this.Id1 = id.Id1;
        this.Id2 = id.Id2;
        this.Id3 = id.Id3;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="Identifier"/> struct. It is a copy.
    /// </summary>
    /// <param name="identifier">The identifier to copy.</param>
    public Identifier(Identifier identifier)
    {
        this.Id0 = identifier.Id0;
        this.Id1 = identifier.Id1;
        this.Id2 = identifier.Id2;
        this.Id3 = identifier.Id3;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="Identifier"/> struct.
    /// </summary>
    /// <param name="b">The identifier, at least 32 bytes. The bytes are not hashed.</param>
    public Identifier(ReadOnlySpan<byte> b)
    {
        if (b.Length < Length)
        {
            throw new ArgumentException($"Length of a byte array must be at least {Length}");
        }

        this.Id0 = BitConverter.ToUInt64(b);
        b = b.Slice(sizeof(ulong));
        this.Id1 = BitConverter.ToUInt64(b);
        b = b.Slice(sizeof(ulong));
        this.Id2 = BitConverter.ToUInt64(b);
        b = b.Slice(sizeof(ulong));
        this.Id3 = BitConverter.ToUInt64(b);
    }

    /// <summary>
    /// Bytes 0 to 7.
    /// </summary>
    [Key(0)]
    public readonly ulong Id0;

    /// <summary>
    /// Bytes 8 to 15.
    /// </summary>
    [Key(1)]
    public readonly ulong Id1;

    /// <summary>
    /// Bytes 16 to 23.
    /// </summary>
    [Key(2)]
    public readonly ulong Id2;

    /// <summary>
    /// Bytes 24 to 31.
    /// </summary>
    [Key(3)]
    public readonly ulong Id3;

    /// <summary>
    /// Copies the 32 bytes of the identifier.
    /// </summary>
    /// <param name="destination">The destination.</param>
    /// <returns><see langword="false"/> if the destination is too short.</returns>
    public bool TryWriteBytes(Span<byte> destination)
    {
        if (destination.Length < Length)
        {
            throw new ArgumentException($"Length of a byte array must be at least {Length}");
        }

        var d = destination;
        BitConverter.TryWriteBytes(d, this.Id0);
        d = d.Slice(8);
        BitConverter.TryWriteBytes(d, this.Id1);
        d = d.Slice(8);
        BitConverter.TryWriteBytes(d, this.Id2);
        d = d.Slice(8);
        BitConverter.TryWriteBytes(d, this.Id3);
        return true;
    }

    /// <summary>
    /// Gets a value indicating whether the identifier is set. The default value is not valid.
    /// </summary>
    public bool IsValid
        => this.Id0 != 0;

    /// <inheritdoc/>
    public bool Equals(Identifier other)
        => this.Id0 == other.Id0 && this.Id1 == other.Id1 && this.Id2 == other.Id2 && this.Id3 == other.Id3;

    /// <summary>
    /// Determines whether two identifiers are equal.
    /// </summary>
    /// <param name="other">The identifier to compare.</param>
    /// <returns><see langword="true"/> if both are equal.</returns>
    public bool Equals(ref Identifier other)
        => this.Id0 == other.Id0 && this.Id1 == other.Id1 && this.Id2 == other.Id2 && this.Id3 == other.Id3;

    /// <inheritdoc/>
    public override int GetHashCode() => (int)this.Id0; // HashCode.Combine(this.Id0, this.Id1, this.Id2, this.Id3);

    /// <summary>
    /// Gets the text form, which <see cref="TryParse"/> can read.
    /// </summary>
    /// <returns>The text form.</returns>
    public override string ToString() => this.ToString(null);

    /// <summary>
    /// Gets the text form or the alias.
    /// </summary>
    /// <param name="conversionOptions">An <see cref="Alias"/> to get the alias if there is one, or <see langword="null"/>.</param>
    /// <returns>The text form.</returns>
    public string ToString(IConversionOptions? conversionOptions)
    {
        Span<char> s = stackalloc char[SeedKeyHelper.RawPublicKeyLengthInBase64];
        this.TryFormat(s, out var written, conversionOptions);
        return s.Slice(0, written).ToString();
    }

    /// <inheritdoc/>
    public int CompareTo(Identifier other)
    {
        if (this.Id0 > other.Id0)
        {
            return 1;
        }
        else if (this.Id0 < other.Id0)
        {
            return -1;
        }

        if (this.Id1 > other.Id1)
        {
            return 1;
        }
        else if (this.Id1 < other.Id1)
        {
            return -1;
        }

        if (this.Id2 > other.Id2)
        {
            return 1;
        }
        else if (this.Id2 < other.Id2)
        {
            return -1;
        }

        if (this.Id3 > other.Id3)
        {
            return 1;
        }
        else if (this.Id3 < other.Id3)
        {
            return -1;
        }

        return 0;
    }

    /// <summary>
    /// Gets the 32 bytes of the identifier.
    /// </summary>
    /// <returns>A span over this instance, which must not outlive it.</returns>
    [UnscopedRef]
    public ReadOnlySpan<byte> AsSpan()
        => MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref Unsafe.AsRef(in this), 1));

    internal Span<byte> UnsafeAsSpan()
        => MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref Unsafe.AsRef(in this), 1));
}
