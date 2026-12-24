// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Netsphere.Misc;

/// <summary>
/// Provides signing, verification, and size estimation for tokens.
/// </summary>
public static class TokenHelper
{
    /// <summary>
    /// The first character of a token in the text form.
    /// </summary>
    public const char StartChar = '{';

    /// <summary>
    /// The last character of a token in the text form.
    /// </summary>
    public const char EndChar = '}';

    /// <summary>
    /// Gets the length of the text form of a token.
    /// </summary>
    /// <typeparam name="T">The type of the token.</typeparam>
    /// <param name="value">A token with the maximum serialized size.</param>
    /// <returns>The number of characters.</returns>
    public static int CalculateMaxStringLength<T>(T value)
        where T : ITinyhandSerializable<T>
    {
        var rentMemory = TinyhandSerializer.SerializeObjectToRentMemory(value);
        var length = 3 + FastBase64Url.GetEncodedLength(rentMemory.Length); // {identifier+base64}
        rentMemory.Return();
        return length;
    }

    /// <summary>
    /// Parses the text form of a token.
    /// </summary>
    /// <typeparam name="T">The type of the token.</typeparam>
    /// <param name="identifier">The character that identifies the type of the token.</param>
    /// <param name="source">The text.</param>
    /// <param name="instance">The token.</param>
    /// <param name="read">The number of characters that were read.</param>
    /// <param name="conversionOptions">Not used.</param>
    /// <returns><see langword="true"/> if the text is valid. The signature of the token is not verified.</returns>
    [SkipLocalsInit]
    public static bool TryParse<T>(char identifier, ReadOnlySpan<char> source, [MaybeNullWhen(false)] out T instance, out int read, IConversionOptions? conversionOptions = default)
        where T : ITinyhandSerializable<T>
    {
        instance = default;
        read = 0;
        source = source.Trim();
        if (source.Length < 3)
        {
            return false;
        }
        else if (source[0] != StartChar || source[1] != identifier)
        {
            return false;
        }

        var last = source.IndexOf(EndChar);
        if (last < 0)
        {
            return false;
        }

        source = source.Slice(2, last - 2);
        var length = FastBase64Url.GetMaxDecodedLength(source.Length); // GetDecodedLength() throws for invalid lengths.
        var spanowner = new SpanOwner<byte>(stackalloc byte[BaseHelper.StackallocThreshold], length);
        try
        {
            var span = spanowner.Span;
            if (!FastBase64Url.TryDecode(source, span, out var decoded))
            {
                return false;
            }

            TinyhandSerializer.TryDeserializeObject<T>(span.Slice(0, decoded), out instance);
            if (instance is null)
            {
                return false;
            }

            read = last + 1;
            return true;
        }
        finally
        {
            spanowner.Dispose();
        }
    }

    /// <summary>
    /// Writes the text form of a token.
    /// </summary>
    /// <typeparam name="T">The type of the token.</typeparam>
    /// <param name="value">The token.</param>
    /// <param name="identifier">The character that identifies the type of the token.</param>
    /// <param name="destination">The destination.</param>
    /// <param name="written">The number of characters written.</param>
    /// <param name="conversionOptions">Not used.</param>
    /// <returns><see langword="false"/> if the destination is too short.</returns>
    public static bool TryFormat<T>(T value, char identifier, Span<char> destination, out int written, IConversionOptions? conversionOptions = default)
        where T : ITinyhandSerializable<T>
    {
        written = 0;
        var b = TinyhandSerializer.SerializeObject(value);
        var length = 3 + FastBase64Url.GetEncodedLength(b.Length);

        if (destination.Length < length)
        {
            return false;
        }

        var span = destination.Slice(2);
        var w = FastBase64Url.Encode(b, span);

        destination[0] = StartChar;
        destination[1] = identifier;
        span = span.Slice(w);
        span[0] = EndChar;

        written = 3 + w;
        return true;
    }

    /// <summary>
    /// Gets the text form of a token.
    /// </summary>
    /// <typeparam name="T">The type of the token.</typeparam>
    /// <param name="value">The token.</param>
    /// <param name="identifier">The character that identifies the type of the token.</param>
    /// <returns>The text.</returns>
    public static string ToBase64<T>(T value, char identifier)
        where T : ITinyhandSerializable<T>
    {
        return "{" + identifier + FastBase64Url.EncodeToString(TinyhandSerializer.SerializeObject(value)) + "}";
    }
}
