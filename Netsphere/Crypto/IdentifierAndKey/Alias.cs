// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics.CodeAnalysis;

namespace Netsphere.Crypto;

/// <summary>
/// Registers short names for identifiers and public keys. The text conversion uses the names instead of the keys.
/// </summary>
public class Alias : IConversionOptions
{
    // Identifier/PublicKey <-> Alias

    /// <summary>
    /// The maximum length of an alias.
    /// </summary>
    public const int MaxAliasLength = 16; // Must be set to RawPublicKeyLengthInBase64 or less.

    /// <summary>
    /// Gets the shared instance. Pass it as <see cref="IConversionOptions"/> to use its aliases in text conversions.
    /// </summary>
    public static Alias Instance { get; } = new();

    private readonly Lock lockPublicKey = new();
    private readonly UnorderedMapSlim<SignaturePublicKey, string> publicKeyToAliasMap = new();
    private readonly Utf16UnorderedMap<SignaturePublicKey> aliasToPublicKeyMap = new();

    private readonly Lock lockIdentifier = new();
    private readonly UnorderedMapSlim<Identifier, string> identifierToAliasMap = new();
    private readonly Utf16UnorderedMap<Identifier> aliasToIdentifierMap = new();

    /// <summary>
    /// Determines whether a text can be an alias.
    /// </summary>
    /// <param name="alias">The text.</param>
    /// <returns><see langword="true"/> if the text starts with an ASCII letter, has only ASCII letters, digits, or underscores, and is not longer than <see cref="MaxAliasLength"/>.</returns>
    public static bool IsValid(ReadOnlySpan<char> alias)
    {
        if (alias.Length == 0 ||
            alias.Length > MaxAliasLength)
        {
            return false;
        }

        if (!IsAlphabet(alias[0]))
        {
            return false;
        }

        for (var i = 1; i < alias.Length; i++)
        {
            if (!IsAlphabetOrDigit(alias[i]) && alias[i] != '_')
            {
                return false;
            }
        }

        return true;

        static bool IsAlphabet(char c)
            => (uint)(c - 'A') <= ('Z' - 'A') || (uint)(c - 'a') <= ('z' - 'a');

        static bool IsAlphabetOrDigit(char c)
            => (uint)(c - 'A') <= ('Z' - 'A') || (uint)(c - 'a') <= ('z' - 'a') || (uint)(c - '0') <= ('9' - '0');
    }

    /// <summary>
    /// Assigns an alias to an identifier. Existing assignments of both are replaced.
    /// </summary>
    /// <param name="alias">The alias.</param>
    /// <param name="identifier">The identifier.</param>
    /// <exception cref="ArgumentException">The alias is not valid (<see cref="IsValid"/>).</exception>
    public void Add(string alias, Identifier identifier)
    {
        if (!IsValid(alias))
        {
            throw new ArgumentException($"Alias must start with a letter and contain only letters, digits, or underscores, up to {MaxAliasLength} characters.", nameof(alias));
        }

        using (this.lockIdentifier.EnterScope())
        {// Remove stale entries in both directions so that the maps remain one-to-one.
            if (this.identifierToAliasMap.Remove(identifier, out var previousAlias))
            {
                this.aliasToIdentifierMap.Remove(previousAlias);
            }

            if (this.aliasToIdentifierMap.TryGetValue(alias, out var previousIdentifier))
            {
                this.identifierToAliasMap.Remove(previousIdentifier);
            }

            this.identifierToAliasMap.AddOrUpdate(identifier, alias);
            this.aliasToIdentifierMap.AddOrUpdate(alias, identifier);
        }
    }

    /// <summary>
    /// Assigns an alias to an identifier. Nothing is changed if the alias or the identifier is already assigned.
    /// </summary>
    /// <param name="alias">The alias.</param>
    /// <param name="identifier">The identifier.</param>
    /// <exception cref="ArgumentException">The alias is not valid (<see cref="IsValid"/>).</exception>
    public void TryAdd(string alias, Identifier identifier)
    {
        if (!IsValid(alias))
        {
            throw new ArgumentException($"Alias must start with a letter and contain only letters, digits, or underscores, up to {MaxAliasLength} characters.", nameof(alias));
        }

        using (this.lockIdentifier.EnterScope())
        {// Add only when neither side is mapped; adding one direction alone would break the correspondence.
            if (!this.identifierToAliasMap.ContainsKey(identifier) &&
                !this.aliasToIdentifierMap.ContainsKey(alias))
            {
                this.identifierToAliasMap.TryAdd(identifier, alias);
                this.aliasToIdentifierMap.TryAdd(alias, identifier);
            }
        }
    }

    /// <summary>
    /// Assigns an alias to a public key. Existing assignments of both are replaced.
    /// </summary>
    /// <param name="alias">The alias.</param>
    /// <param name="publicKey">The public key.</param>
    /// <exception cref="ArgumentException">The alias is not valid (<see cref="IsValid"/>).</exception>
    public void Add(string alias, SignaturePublicKey publicKey)
    {
        if (!IsValid(alias))
        {
            throw new ArgumentException($"Alias must start with a letter and contain only letters, digits, or underscores, up to {MaxAliasLength} characters.", nameof(alias));
        }

        using (this.lockPublicKey.EnterScope())
        {// Remove stale entries in both directions so that the maps remain one-to-one.
            if (this.publicKeyToAliasMap.Remove(publicKey, out var previousAlias))
            {
                this.aliasToPublicKeyMap.Remove(previousAlias);
            }

            if (this.aliasToPublicKeyMap.TryGetValue(alias, out var previousPublicKey))
            {
                this.publicKeyToAliasMap.Remove(previousPublicKey);
            }

            this.publicKeyToAliasMap.AddOrUpdate(publicKey, alias);
            this.aliasToPublicKeyMap.AddOrUpdate(alias, publicKey);
        }
    }

    /// <summary>
    /// Assigns an alias to a public key. Nothing is changed if the alias or the public key is already assigned.
    /// </summary>
    /// <param name="alias">The alias.</param>
    /// <param name="publicKey">The public key.</param>
    /// <exception cref="ArgumentException">The alias is not valid (<see cref="IsValid"/>).</exception>
    public void TryAdd(string alias, SignaturePublicKey publicKey)
    {
        if (!IsValid(alias))
        {
            throw new ArgumentException($"Alias must start with a letter and contain only letters, digits, or underscores, up to {MaxAliasLength} characters.", nameof(alias));
        }

        using (this.lockPublicKey.EnterScope())
        {// Add only when neither side is mapped; adding one direction alone would break the correspondence.
            if (!this.publicKeyToAliasMap.ContainsKey(publicKey) &&
                !this.aliasToPublicKeyMap.ContainsKey(alias))
            {
                this.publicKeyToAliasMap.TryAdd(publicKey, alias);
                this.aliasToPublicKeyMap.TryAdd(alias, publicKey);
            }
        }
    }

    /// <summary>
    /// Removes the alias of a public key.
    /// </summary>
    /// <param name="publicKey">The public key.</param>
    /// <returns><see langword="true"/> if the public key had an alias.</returns>
    public bool Remove(SignaturePublicKey publicKey)
    {
        using (this.lockPublicKey.EnterScope())
        {
            if (this.publicKeyToAliasMap.Remove(publicKey, out var alias))
            {
                this.aliasToPublicKeyMap.Remove(alias);
                return true;
            }
            else
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Removes the alias of an identifier.
    /// </summary>
    /// <param name="identifier">The identifier.</param>
    /// <returns><see langword="true"/> if the identifier had an alias.</returns>
    public bool Remove(Identifier identifier)
    {
        using (this.lockIdentifier.EnterScope())
        {
            if (this.identifierToAliasMap.Remove(identifier, out var alias))
            {
                this.aliasToIdentifierMap.Remove(alias);
                return true;
            }
            else
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Removes the aliases of all public keys.
    /// </summary>
    public void ClearPublicKeyAlias()
    {
        using (this.lockPublicKey.EnterScope())
        {
            this.publicKeyToAliasMap.Clear();
            this.aliasToPublicKeyMap.Clear();
        }
    }

    /// <summary>
    /// Removes the aliases of all identifiers.
    /// </summary>
    public void ClearIdentifierAlias()
    {
        using (this.lockIdentifier.EnterScope())
        {
            this.identifierToAliasMap.Clear();
            this.aliasToIdentifierMap.Clear();
        }
    }

    /// <summary>
    /// Gets the alias of a public key.
    /// </summary>
    /// <param name="publicKey">The public key.</param>
    /// <param name="alias">The alias.</param>
    /// <returns><see langword="true"/> if the public key has an alias.</returns>
    public bool TryGetAliasFromPublicKey(SignaturePublicKey publicKey, [MaybeNullWhen(false)] out string alias)
    {
        using (this.lockPublicKey.EnterScope())
        {
            return this.publicKeyToAliasMap.TryGetValue(publicKey, out alias);
        }
    }

    /// <summary>
    /// Gets the public key of an alias.
    /// </summary>
    /// <param name="alias">The alias.</param>
    /// <param name="publicKey">The public key.</param>
    /// <returns><see langword="true"/> if the alias is assigned to a public key.</returns>
    public bool TryGetPublicKeyFromAlias(ReadOnlySpan<char> alias, out SignaturePublicKey publicKey)
    {
        using (this.lockPublicKey.EnterScope())
        {
            return this.aliasToPublicKeyMap.TryGetValue(alias, out publicKey);
        }
    }

    /// <summary>
    /// Gets the alias of an identifier.
    /// </summary>
    /// <param name="identifier">The identifier.</param>
    /// <param name="alias">The alias.</param>
    /// <returns><see langword="true"/> if the identifier has an alias.</returns>
    public bool TryGetAliasFromIdentifier(Identifier identifier, [MaybeNullWhen(false)] out string alias)
    {
        using (this.lockIdentifier.EnterScope())
        {
            return this.identifierToAliasMap.TryGetValue(identifier, out alias);
        }
    }

    /// <summary>
    /// Gets the identifier of an alias.
    /// </summary>
    /// <param name="alias">The alias.</param>
    /// <param name="identifier">The identifier.</param>
    /// <returns><see langword="true"/> if the alias is assigned to an identifier.</returns>
    public bool TryGetIdentifierFromAlias(ReadOnlySpan<char> alias, out Identifier identifier)
    {
        using (this.lockIdentifier.EnterScope())
        {
            return this.aliasToIdentifierMap.TryGetValue(alias, out identifier);
        }
    }

    T? IConversionOptions.GetOption<T>()
        where T : class
    {
        if (typeof(T) == typeof(Alias))
        {
            return this as T;
        }

        return default;
    }
}
