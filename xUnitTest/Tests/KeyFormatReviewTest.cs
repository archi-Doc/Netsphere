// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Text;
using Arc;
using Arc.Crypto;
using Netsphere.Crypto;
using Xunit;

namespace xUnitTest.NetsphereTest;

public class KeyFormatReviewTest
{
    private static readonly byte[] Seed = Enumerable.Range(1, SeedKeyHelper.SeedSize).Select(x => (byte)x).ToArray();
    private static readonly byte[] Message = Encoding.UTF8.GetBytes("message");

    [Theory]
    [InlineData(KeyOrientation.Encryption)]
    [InlineData(KeyOrientation.Signature)]
    [InlineData(KeyOrientation.NotSpecified)]
    public void SeedKeyTextKeepsTheSeedAndItsOrientation(KeyOrientation orientation)
    {
        var seedKey = SeedKey.New(Seed, orientation);
        var text = seedKey.UnsafeToString();
        Assert.Equal(seedKey.GetStringLength(), text.Length);
        Assert.Equal("SeedKey", seedKey.ToString()); // The secret must not leak through ToString().

        Assert.True(SeedKey.TryParse($"  {text}/next", out var parsed, out var read));
        Assert.Equal(text.Length, read);
        Assert.Equal(orientation, parsed.KeyOrientation);
        Assert.Equal(seedKey, parsed);
        Assert.Equal(seedKey.GetHashCode(), parsed.GetHashCode());
        Assert.Equal(seedKey.GetEncryptionPublicKey(), parsed.GetEncryptionPublicKey());
        Assert.Equal(seedKey.GetSignaturePublicKey(), parsed.GetSignaturePublicKey());
    }

    [Fact]
    public void ShortDestinationReceivesTheSeedWithoutItsPublicKey()
    {
        var seedKey = SeedKey.NewSignature(Seed);
        Span<char> destination = stackalloc char[SeedKey.MaxStringLength];
        Assert.False(seedKey.TryFormat(destination.Slice(0, SeedKeyHelper.SeedLengthInBase64 - 1), out var written));
        Assert.Equal(0, written);

        Assert.True(seedKey.TryFormat(destination.Slice(0, SeedKeyHelper.SeedLengthInBase64), out written));
        Assert.Equal(SeedKeyHelper.SeedLengthInBase64, written);
        Assert.True(SeedKey.TryParse(destination.Slice(0, written), out var parsed));
        Assert.Equal(seedKey, parsed);
        Assert.Equal(KeyOrientation.NotSpecified, parsed.KeyOrientation);

        Assert.True(seedKey.TryFormat(destination, out written));
        Assert.Equal(seedKey.UnsafeToString(), destination.Slice(0, written).ToString());
    }

    [Fact]
    public void MalformedSeedKeyTextIsRejected()
    {
        var text = SeedKey.NewSignature(Seed).UnsafeToString();
        var seedOnly = text.Substring(0, SeedKeyHelper.SeedLengthInBase64);
        var wrongCharacter = seedOnly[3] == 'A' ? 'B' : 'A';
        string[] malformed =
        [
            string.Empty,
            "seed",
            "!!!",
            "!!!!!!",
            seedOnly.Substring(0, seedOnly.Length - 1), // No closing bracket
            seedOnly.Remove(3, 1), // Length
            $"!!!{wrongCharacter}{seedOnly.Substring(4)}", // Checksum
            seedOnly + "(s:", // Truncated public key
            seedOnly + "(x!" + text.Substring(seedOnly.Length + 3), // Unknown orientation
            seedOnly + "(s!" + new string('A', SeedKeyHelper.RawPublicKeyLengthInBase64) + ")", // Public key checksum
            seedOnly + SeedKey.NewSignature().GetSignaturePublicKey(), // Another key pair
            seedOnly + SeedKey.NewEncryption().GetEncryptionPublicKey(),
        ];

        foreach (var x in malformed)
        {
            Assert.False(SeedKey.TryParse(x, out var parsed, out var read), x);
            Assert.Null(parsed);
            Assert.Equal(0, read);
        }
    }

    [Fact]
    public void DerivedSeedKeysDependOnTheBaseKeyAndTheAdditionalData()
    {
        var seedKey = SeedKey.NewEncryption(Seed);
        var derived = SeedKey.New(seedKey, [1]);
        Assert.Equal(KeyOrientation.Encryption, derived.KeyOrientation);
        Assert.Equal(derived, SeedKey.New(SeedKey.NewEncryption(Seed), [1]));
        Assert.NotEqual(derived, SeedKey.New(seedKey, [2]));
        Assert.NotEqual(derived, SeedKey.New(SeedKey.NewEncryption(), [1]));
        Assert.NotEqual(derived, seedKey);

        Assert.Throws<ArgumentException>(() => SeedKey.New(SeedKey.Invalid, [1]));
        Assert.ThrowsAny<ArgumentException>(() => SeedKey.New(new byte[SeedKeyHelper.SeedSize - 1], KeyOrientation.Signature));
    }

    [Fact]
    public void ClearedSeedKeyFailsInsteadOfUsingAZeroKey()
    {
        var seedKey = SeedKey.NewSignature(Seed);
        Assert.True(seedKey.GetSignaturePublicKey().IsValid);
        seedKey.Dispose();

        Assert.False(seedKey.IsValid);
        Assert.Equal(KeyOrientation.NotSpecified, seedKey.KeyOrientation);
        Assert.Equal(SeedKey.Invalid, seedKey);
        Assert.Empty(seedKey.UnsafeToString());
        Assert.Throws<InvalidOperationException>(() => seedKey.GetSignaturePublicKey());
        Assert.Throws<InvalidOperationException>(() => seedKey.GetEncryptionPublicKey());
        Assert.Throws<InvalidOperationException>(() => seedKey.Sign(Message, new byte[CryptoSign.SignatureSize]));
    }

    [Fact]
    public void BoxEncryptionWorksBetweenSeedKeysAndRawKeys()
    {
        var alice = SeedKey.NewEncryption(Seed);
        var bobSecret = new byte[CryptoBox.SecretKeySize];
        var bobPublicBytes = new byte[CryptoBox.PublicKeySize];
        CryptoBox.CreateKeyPair(Enumerable.Repeat((byte)7, CryptoBox.SeedSize).ToArray(), bobSecret, bobPublicBytes);
        var bobPublic = new EncryptionPublicKey(bobPublicBytes);
        Assert.True(alice.GetEncryptionPublicKeySpan().SequenceEqual(alice.GetEncryptionPublicKey().AsSpan()));

        var nonce = new byte[CryptoBox.NonceSize];
        var cipher = new byte[Message.Length + CryptoBox.MacSize];
        var data = new byte[Message.Length];

        // Alice -> Bob
        Assert.True(alice.TryEncrypt(Message, nonce, bobPublic.AsSpan(), cipher));
        Assert.True(alice.GetEncryptionPublicKey().TryDecrypt(cipher, nonce, bobSecret, data));
        Assert.Equal(Message, data);

        // Bob -> Alice
        nonce[0]++;
        Assert.True(alice.GetEncryptionPublicKey().TryEncrypt(Message, nonce, bobSecret, cipher));
        Array.Clear(data);
        Assert.True(alice.TryDecrypt(cipher, nonce, bobPublic.AsSpan(), data));
        Assert.Equal(Message, data);

        // Modified data and another nonce
        cipher[0] ^= 1;
        Assert.False(alice.TryDecrypt(cipher, nonce, bobPublic.AsSpan(), data));
        cipher[0] ^= 1;
        nonce[0]++;
        Assert.False(alice.TryDecrypt(cipher, nonce, bobPublic.AsSpan(), data));
        Assert.False(alice.GetEncryptionPublicKey().TryDecrypt(cipher, nonce, bobSecret, data));
    }

    [Fact]
    public void BoxEncryptionRejectsBuffersOfTheWrongSize()
    {
        var seedKey = SeedKey.NewEncryption(Seed);
        var publicKey = seedKey.GetEncryptionPublicKey();
        var key = new byte[CryptoBox.PublicKeySize];
        var nonce = new byte[CryptoBox.NonceSize];
        var cipher = new byte[Message.Length + CryptoBox.MacSize];
        var data = new byte[Message.Length];
        publicKey.AsSpan().CopyTo(key);

        Assert.False(seedKey.TryEncrypt(Message, nonce.AsSpan(1), key, cipher));
        Assert.False(seedKey.TryEncrypt(Message, nonce, key.AsSpan(1), cipher));
        Assert.False(seedKey.TryEncrypt(Message, nonce, key, cipher.AsSpan(1)));
        Assert.False(seedKey.TryDecrypt(cipher, nonce.AsSpan(1), key, data));
        Assert.False(seedKey.TryDecrypt(cipher, nonce, key.AsSpan(1), data));
        Assert.False(seedKey.TryDecrypt(cipher, nonce, key, data.AsSpan(1)));

        Assert.False(publicKey.TryEncrypt(Message, nonce.AsSpan(1), key, cipher));
        Assert.False(publicKey.TryEncrypt(Message, nonce, key.AsSpan(1), cipher));
        Assert.False(publicKey.TryEncrypt(Message, nonce, key, cipher.AsSpan(1)));
        Assert.False(publicKey.TryDecrypt(cipher, nonce.AsSpan(1), key, data));
        Assert.False(publicKey.TryDecrypt(cipher, nonce, key.AsSpan(1), data));
        Assert.False(publicKey.TryDecrypt(cipher, nonce, key, data.AsSpan(1)));
    }

    [Fact]
    public void KeyAgreementMatchesOnBothSidesAndRejectsUnusableKeys()
    {
        var alice = SeedKey.NewEncryption();
        var bob = SeedKey.NewEncryption();
        var material = new byte[CryptoBox.SharedSecretSize];
        var material2 = new byte[CryptoBox.SharedSecretSize];
        alice.DeriveKeyMaterial(bob.GetEncryptionPublicKey(), material);
        Assert.True(bob.TryDeriveKeyMaterial(alice.GetEncryptionPublicKey(), material2));
        Assert.Equal(material, material2);
        Assert.Contains(material, x => x != 0);

        Assert.False(alice.TryDeriveKeyMaterial(default, material)); // Low-order point
        Assert.False(alice.TryDeriveKeyMaterial(bob.GetEncryptionPublicKey(), material.AsSpan(1)));
        Assert.ThrowsAny<ArgumentException>(() => alice.DeriveKeyMaterial(bob.GetEncryptionPublicKey(), material.AsSpan(1)));
    }

    [Fact]
    public void SignatureIsBoundToTheMessageAndTheKey()
    {
        var seedKey = SeedKey.NewSignature(Seed);
        var publicKey = seedKey.GetSignaturePublicKey();
        Assert.True(seedKey.GetSignaturePublicKeySpan().SequenceEqual(publicKey.AsSpan()));

        var signature = new byte[CryptoSign.SignatureSize];
        seedKey.Sign(Message, signature);
        Assert.True(publicKey.Verify(Message, signature));
        Assert.False(publicKey.Verify(Message.AsSpan(1), signature));
        Assert.False(publicKey.Verify(Message, signature.AsSpan(1)));
        Assert.False(SeedKey.NewSignature().GetSignaturePublicKey().Verify(Message, signature));
        Assert.ThrowsAny<ArgumentException>(() => seedKey.Sign(Message, signature.AsSpan(1)));
    }

    [Fact]
    public void PublicKeysConvertBetweenSignatureAndEncryption()
    {
        var seedKey = SeedKey.New(Seed, KeyOrientation.NotSpecified);
        var encryptionKey = seedKey.GetEncryptionPublicKey();
        var signatureKey = seedKey.GetSignaturePublicKey();
        Assert.Equal(encryptionKey, signatureKey.ConvertToEncryptionPublicKey());
        Assert.Equal(signatureKey, encryptionKey.ConvertToSignaturePublicKey());
    }

    [Fact]
    public void PublicKeyTextIsReadInEveryForm()
    {
        var publicKey = SeedKey.NewEncryption(Seed).GetEncryptionPublicKey();
        var text = publicKey.ToString();
        Assert.StartsWith("(e!", text);
        Assert.Equal(EncryptionPublicKey.MaxStringLength, text.Length);
        Assert.Equal(publicKey.GetStringLength(), text.Length);

        Span<char> destination = stackalloc char[EncryptionPublicKey.MaxStringLength];
        Assert.True(publicKey.TryFormatWithoutBracket(destination, out var written));
        var raw = destination.Slice(0, written).ToString();
        Assert.Equal(text.Substring(3, text.Length - 4), raw);
        Assert.False(publicKey.TryFormatWithoutBracket(destination.Slice(0, written - 1), out written));
        Assert.Equal(0, written);
        Assert.False(publicKey.TryFormat(destination.Slice(1), out written));
        Assert.Equal(0, written);

        foreach (var x in (string[])[text, $"(e:{raw})", $"({raw})", raw])
        {
            Assert.True(EncryptionPublicKey.TryParse(x + "/next", out var parsed, out var read), x);
            Assert.Equal(publicKey, parsed);
            Assert.Equal(x.Length, read);
        }

        foreach (var x in (string[])[$"(s!{raw})", $"(e!{raw}", raw.Substring(1), $"(B{raw.Substring(1)})", string.Empty])
        {
            Assert.False(EncryptionPublicKey.TryParse(x, out var parsed, out _), x);
            Assert.False(parsed.IsValid);
        }

        Assert.True(EncryptionPublicKey.TryParse("(*)", out var invalid, out _));
        Assert.False(invalid.Validate());
        Assert.Equal("(*)", invalid.ToString());
        Assert.Throws<ArgumentException>(() => new EncryptionPublicKey(new byte[31]));
        Assert.Throws<ArgumentException>(() => new SignaturePublicKey(new byte[31]));
    }

    [Fact]
    public void KeyOrientationMatchesItsTextIdentifier()
    {
        Assert.Equal(KeyOrientation.Encryption, SeedKeyHelper.IdentifierToOrientation('e'));
        Assert.Equal(KeyOrientation.Signature, SeedKeyHelper.IdentifierToOrientation('s'));
        Assert.Equal(KeyOrientation.NotSpecified, SeedKeyHelper.IdentifierToOrientation('x'));
        Assert.Equal('e', SeedKeyHelper.OrientationToIdentifier(KeyOrientation.Encryption));
        Assert.Equal('s', SeedKeyHelper.OrientationToIdentifier(KeyOrientation.Signature));
        Assert.Equal((char)0, SeedKeyHelper.OrientationToIdentifier(KeyOrientation.NotSpecified));
        Assert.ThrowsAny<ArgumentException>(() => SeedKeyHelper.TryParsePublicKey(KeyOrientation.Encryption, "key", new byte[SeedKeyHelper.PublicKeySize], out _));
    }

    [Fact]
    public void IdentifiersAreOrderedByEachWord()
    {
        Identifier[] sorted = [Identifier.Zero, new(0, 0, 0, 1), new(0, 0, 1, 0), new(0, 1, 0, 0), Identifier.One, new(1ul, 0, 0, 1), Identifier.Two, Identifier.Three];
        for (var i = 0; i < sorted.Length; i++)
        {
            for (var j = 0; j < sorted.Length; j++)
            {
                Assert.Equal(i.CompareTo(j), sorted[i].CompareTo(sorted[j]));
                Assert.Equal(i == j, sorted[i].Equals(sorted[j]));
                Assert.Equal(i == j, sorted[i].Equals(ref sorted[j]));
            }
        }

        Assert.False(Identifier.Zero.IsValid);
        Assert.True(Identifier.One.IsValid);
        Assert.Equal(Identifier.Two, new Identifier(2ul));
        Assert.Equal(Identifier.Three, new Identifier(Identifier.Three));
        Assert.Equal(new Identifier(1, 2, 3, 4), new Identifier((1ul, 2ul, 3ul, 4ul)));
    }

    [Fact]
    public void IdentifierBytesAndTextRoundTrip()
    {
        var identifier = Identifier.FromReadOnlySpan(Message);
        Assert.NotEqual(identifier, Identifier.FromReadOnlySpan([]));

        var bytes = new byte[Identifier.Length];
        Assert.True(identifier.TryWriteBytes(bytes));
        Assert.Equal(identifier, new Identifier(bytes));
        Assert.True(identifier.AsSpan().SequenceEqual(bytes));
        Assert.Throws<ArgumentException>(() => identifier.TryWriteBytes(new byte[Identifier.Length - 1]));
        Assert.Throws<ArgumentException>(() => new Identifier(new byte[Identifier.Length - 1]));

        var text = identifier.ToString();
        Assert.Equal(identifier.GetStringLength(), text.Length);
        Assert.Equal(Identifier.MaxStringLength, text.Length);
        Assert.False(identifier.TryFormat(new char[text.Length - 1], out var written));
        Assert.Equal(0, written);

        var wrongCharacter = text[0] == 'A' ? 'B' : 'A';
        Assert.False(Identifier.TryParse(wrongCharacter + text.Substring(1), out _, out _));
        Assert.False(Identifier.TryParse(string.Empty, out _, out _));
    }

    [Fact]
    public void IdentifierAliasesRemainOneToOne()
    {
        var alias = new Alias();
        alias.Add("one", Identifier.One);
        alias.Add("uno", Identifier.One); // Another name for the same identifier
        Assert.False(alias.TryGetIdentifierFromAlias("one", out _));
        Assert.True(alias.TryGetAliasFromIdentifier(Identifier.One, out var name));
        Assert.Equal("uno", name);

        alias.Add("uno", Identifier.Two); // Another identifier for the same name
        Assert.False(alias.TryGetAliasFromIdentifier(Identifier.One, out _));
        Assert.True(alias.TryGetIdentifierFromAlias("uno", out var identifier));
        Assert.Equal(Identifier.Two, identifier);

        alias.TryAdd("dos", Identifier.Two); // Both sides must be unused.
        alias.TryAdd("uno", Identifier.Three);
        Assert.False(alias.TryGetIdentifierFromAlias("dos", out _));
        Assert.False(alias.TryGetAliasFromIdentifier(Identifier.Three, out _));
        alias.TryAdd("tres", Identifier.Three);
        Assert.True(alias.TryGetIdentifierFromAlias("tres", out identifier));
        Assert.Equal(Identifier.Three, identifier);

        Assert.Equal("tres", Identifier.Three.ToString(alias));
        Assert.True(Identifier.TryParse("tres/next", out identifier, out var read, alias));
        Assert.Equal(4, read);
        Assert.Equal(Identifier.Three, identifier);
        Assert.False(Identifier.Three.TryFormat(new char[3], out var written, alias));
        Assert.Equal(0, written);

        Assert.True(alias.Remove(Identifier.Three));
        Assert.False(alias.Remove(Identifier.Three));
        Assert.False(alias.TryGetIdentifierFromAlias("tres", out _));
        alias.ClearIdentifierAlias();
        Assert.False(alias.TryGetIdentifierFromAlias("uno", out _));
        Assert.False(alias.TryGetAliasFromIdentifier(Identifier.Two, out _));
    }

    [Fact]
    public void PublicKeyAliasesRemainOneToOne()
    {
        var alias = new Alias();
        var first = SeedKey.NewSignature().GetSignaturePublicKey();
        var second = SeedKey.NewSignature().GetSignaturePublicKey();
        alias.Add("first", first);
        alias.Add("renamed", first);
        Assert.False(alias.TryGetPublicKeyFromAlias("first", out _));
        alias.Add("renamed", second);
        Assert.False(alias.TryGetAliasFromPublicKey(first, out _));
        Assert.True(alias.TryGetPublicKeyFromAlias("renamed", out var publicKey));
        Assert.Equal(second, publicKey);

        alias.TryAdd("renamed", first);
        alias.TryAdd("other", second);
        Assert.False(alias.TryGetAliasFromPublicKey(first, out _));
        Assert.False(alias.TryGetPublicKeyFromAlias("other", out _));
        alias.TryAdd("first", first);
        Assert.Equal("first", first.ToString(alias));

        Span<char> destination = stackalloc char[5];
        Assert.True(first.TryFormatWithoutBracket(destination, out var written, alias));
        Assert.Equal("first", destination.Slice(0, written).ToString());
        Assert.False(first.TryFormat(destination.Slice(1), out written, alias));
        Assert.Equal(0, written);
        Assert.False(first.TryFormatWithoutBracket(destination.Slice(1), out written, alias));
        Assert.Equal(0, written);

        Assert.True(alias.Remove(first));
        Assert.False(alias.Remove(first));
        Assert.StartsWith("(s!", first.ToString(alias));
        alias.ClearPublicKeyAlias();
        Assert.False(alias.TryGetPublicKeyFromAlias("renamed", out _));
        Assert.False(alias.TryGetAliasFromPublicKey(second, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("1st")]
    [InlineData("with space")]
    [InlineData("seventeen_letters")]
    public void InvalidAliasIsRejected(string name)
    {
        var alias = new Alias();
        Assert.False(Alias.IsValid(name));
        Assert.Throws<ArgumentException>(() => alias.Add(name, Identifier.One));
        Assert.Throws<ArgumentException>(() => alias.TryAdd(name, Identifier.One));
        Assert.Throws<ArgumentException>(() => alias.Add(name, default(SignaturePublicKey)));
        Assert.Throws<ArgumentException>(() => alias.TryAdd(name, default(SignaturePublicKey)));
    }
}
