// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Text;
using Arc;
using Arc.Crypto;
using Netsphere;
using Netsphere.Crypto;
using Tinyhand;
using Xunit;

namespace xUnitTest.NetsphereTest;

public class CryptoMiscAuditTest
{
    private const ulong Salt = 123;
    private static readonly byte[] Message = Encoding.UTF8.GetBytes("message");

    [Fact]
    public void SeedKeyDeserializedIntoAnExistingInstanceUsesTheNewSeed()
    {
        var a = SeedKey.NewSignature();
        var b = SeedKey.NewSignature();
        _ = a.GetSignaturePublicKey(); // Derive and cache the key pair of the first seed.
        _ = a.GetEncryptionPublicKey();

        SeedKey? target = a;
        TinyhandSerializer.DeserializeObject(TinyhandSerializer.SerializeObject(b), ref target);
        Assert.Same(a, target);
        Assert.Equal(b, a);
        Assert.Equal(b.GetSignaturePublicKey(), a.GetSignaturePublicKey());
        Assert.Equal(b.GetEncryptionPublicKey(), a.GetEncryptionPublicKey());
        Assert.True(SeedKey.TryParse(a.UnsafeToString(), out var parsed)); // The text holds the seed and the public key of the same seed.
        Assert.Equal(b, parsed);

        var signature = new byte[CryptoSign.SignatureSize];
        a.Sign(Message, signature);
        Assert.True(b.GetSignaturePublicKey().Verify(Message, signature));
    }

    [Theory]
    [InlineData(KeyOrientation.Encryption)]
    [InlineData(KeyOrientation.Signature)]
    [InlineData(KeyOrientation.NotSpecified)]
    public void SeedKeyDeserializedIntoAnExistingInstanceTakesTheOrientationOfTheData(KeyOrientation orientation)
    {
        var source = SeedKey.New(orientation);
        SeedKey? target = orientation == KeyOrientation.Signature ? SeedKey.NewEncryption() : SeedKey.NewSignature();
        _ = target.GetSignaturePublicKey();

        // NotSpecified is written as nil, which keeps the value of an existing instance.
        TinyhandSerializer.DeserializeObject(TinyhandSerializer.SerializeObject(source), ref target);
        Assert.NotNull(target);
        Assert.Equal(orientation, target.KeyOrientation);
        Assert.Equal(source.UnsafeToString(), target.UnsafeToString());
    }

    [Fact]
    public void AFailedDeserializationDoesNotLeaveTheKeyPairOfAnotherSeed()
    {
        var a = SeedKey.NewSignature();
        var publicKey = a.GetSignaturePublicKey(); // Cached
        var data = TinyhandSerializer.SerializeObject(SeedKey.NewSignature());
        data[^1] = 0xc3; // The orientation is the last element; 'true' is not a number.

        SeedKey? target = a;
        Assert.ThrowsAny<Exception>(() => TinyhandSerializer.DeserializeObject(data, ref target));
        Assert.Same(a, target);

        // The seed was read before the failure: the instance must not combine it with the former key pair.
        Assert.True(a.IsValid);
        Assert.NotEqual(publicKey, a.GetSignaturePublicKey());
        Assert.True(SeedKey.TryParse(a.UnsafeToString(), out var parsed));
        Assert.Equal(a, parsed);
        Assert.Equal(parsed.GetSignaturePublicKey(), a.GetSignaturePublicKey());
    }

    [Theory]
    [InlineData(KeyOrientation.Encryption)]
    [InlineData(KeyOrientation.Signature)]
    [InlineData(KeyOrientation.NotSpecified)]
    public void SeedKeyRoundTripKeepsTheSeedAndTheOrientation(KeyOrientation orientation)
    {
        var seedKey = SeedKey.New(orientation);
        var restored = TinyhandSerializer.Deserialize<SeedKey>(TinyhandSerializer.Serialize(seedKey));
        Assert.NotNull(restored);
        Assert.NotSame(seedKey, restored);
        Assert.Equal(seedKey, restored);
        Assert.Equal(orientation, restored.KeyOrientation);
        Assert.Equal(seedKey.UnsafeToString(), restored.UnsafeToString());
        Assert.Equal(seedKey.GetEncryptionPublicKey(), restored.GetEncryptionPublicKey());
        Assert.Equal(seedKey.GetSignaturePublicKey(), restored.GetSignaturePublicKey());

        // A key without a seed stays invalid.
        var invalid = TinyhandSerializer.Deserialize<SeedKey>(TinyhandSerializer.Serialize(SeedKey.Invalid));
        Assert.NotNull(invalid);
        Assert.False(invalid.IsValid);
        Assert.Equal(SeedKey.Invalid, invalid);
    }

    [Fact]
    public void DeserializationDoesNotWriteIntoTheInvalidSeedKey()
    {
        var first = new CryptoMiscAuditSeedKeyHolder { Key = SeedKey.NewSignature(), };
        var second = new CryptoMiscAuditSeedKeyHolder { Key = SeedKey.NewSignature(), };
        try
        {// Tinyhand deserializes a member into the instance that its initializer created.
            var restored = TinyhandSerializer.Deserialize<CryptoMiscAuditSeedKeyHolder>(TinyhandSerializer.Serialize(first));
            var restored2 = TinyhandSerializer.Deserialize<CryptoMiscAuditSeedKeyHolder>(TinyhandSerializer.Serialize(second));
            Assert.NotNull(restored);
            Assert.NotNull(restored2);
            Assert.False(SeedKey.Invalid.IsValid);
            Assert.NotSame(restored.Key, restored2.Key);
            Assert.Equal(first.Key, restored.Key);
            Assert.Equal(second.Key, restored2.Key);
            Assert.Equal(first.Key.GetSignaturePublicKey(), restored.Key.GetSignaturePublicKey());

            SeedKey? target = SeedKey.Invalid;
            TinyhandSerializer.DeserializeObject(TinyhandSerializer.SerializeObject(first.Key), ref target);
            Assert.Equal(first.Key, target);
            Assert.False(SeedKey.Invalid.IsValid);
            Assert.NotSame(SeedKey.Invalid, SeedKey.Invalid);
        }
        finally
        {// A shared instance would hold a secret now: do not leave it to the other tests.
            SeedKey.Invalid.Clear();
        }
    }

    [Fact]
    public void AuthenticationTokenSignatureCoversEverySignedMember()
    {
        var seedKey = SeedKey.NewSignature();
        var token = AuthenticationToken.UnsafeConstructor();
        Assert.True(seedKey.SignWithSalt(token, Salt));
        AssertSignatureCoversTheSignedMembers(token, seedKey);
    }

    [Fact]
    public void CertificateTokenSignatureCoversEverySignedMember()
    {
        var seedKey = SeedKey.NewSignature();
        var token = new CertificateToken<ConnectionAgreement>(new ConnectionAgreement());
        Assert.True(seedKey.SignWithSalt(token, Salt));
        AssertSignatureCoversTheSignedMembers(token, seedKey);
    }

    [Theory]
    [InlineData(nameof(ConnectionAgreement.MaxTransmissions))]
    [InlineData(nameof(ConnectionAgreement.MaxBlockSize))]
    [InlineData(nameof(ConnectionAgreement.MaxStreamLength))]
    [InlineData(nameof(ConnectionAgreement.StreamBufferSize))]
    [InlineData(nameof(ConnectionAgreement.EnableBidirectionalConnection))]
    [InlineData(nameof(ConnectionAgreement.MinimumConnectionRetentionMics))]
    [InlineData(nameof(ConnectionAgreement.TransmissionTimeout))]
    public void CertificateTokenSignatureCoversEveryMemberOfTheTarget(string member)
    {
        var seedKey = SeedKey.NewSignature();
        var agreement = new ConnectionAgreement();
        var token = new CertificateToken<ConnectionAgreement>(agreement);
        Assert.True(seedKey.SignWithSalt(token, Salt));
        Assert.True(token.ValidateAndVerify(Salt));

        token.Target = member switch
        {
            nameof(ConnectionAgreement.MaxTransmissions) => agreement with { MaxTransmissions = agreement.MaxTransmissions + 1, },
            nameof(ConnectionAgreement.MaxBlockSize) => agreement with { MaxBlockSize = agreement.MaxBlockSize + 1, },
            nameof(ConnectionAgreement.MaxStreamLength) => agreement with { MaxStreamLength = agreement.MaxStreamLength + 1, },
            nameof(ConnectionAgreement.StreamBufferSize) => agreement with { StreamBufferSize = agreement.StreamBufferSize + 1, },
            nameof(ConnectionAgreement.EnableBidirectionalConnection) => agreement with { EnableBidirectionalConnection = !agreement.EnableBidirectionalConnection, },
            nameof(ConnectionAgreement.MinimumConnectionRetentionMics) => agreement with { MinimumConnectionRetentionMics = agreement.MinimumConnectionRetentionMics + 1, },
            nameof(ConnectionAgreement.TransmissionTimeout) => agreement with { TransmissionTimeout = agreement.TransmissionTimeout + TimeSpan.FromSeconds(1), },
            _ => throw new ArgumentOutOfRangeException(nameof(member)),
        };
        Assert.NotEqual(agreement, token.Target);
        Assert.False(token.ValidateAndVerify(Salt));

        token.Target = agreement with { }; // An equal copy
        Assert.True(token.ValidateAndVerify(Salt));
    }

    [Fact]
    public void CertificateTokenSignatureCoversANestedToken()
    {
        var seedKey = SeedKey.NewSignature();
        var inner = AuthenticationToken.UnsafeConstructor();
        Assert.True(seedKey.SignWithSalt(inner, 1));
        var token = new CertificateToken<AuthenticationToken>(inner);
        Assert.True(seedKey.SignWithSalt(token, Salt));
        Assert.True(token.ValidateAndVerify(Salt));

        inner.Salt++;
        Assert.False(token.ValidateAndVerify(Salt));
        inner.Salt--;
        Assert.True(token.ValidateAndVerify(Salt));

        inner.SignedMics++;
        Assert.False(token.ValidateAndVerify(Salt));
        inner.SignedMics--;
        Assert.True(token.ValidateAndVerify(Salt));

        inner.PublicKey = SeedKey.NewSignature().GetSignaturePublicKey();
        Assert.False(token.ValidateAndVerify(Salt));
        inner.PublicKey = seedKey.GetSignaturePublicKey();
        Assert.True(token.ValidateAndVerify(Salt));

        // The level of a signature excludes it from all signed data, so the inner token is verified by itself.
        Assert.True(inner.ValidateAndVerify(1));
        inner.Signature[0] ^= 1;
        Assert.False(inner.ValidateAndVerify(1));
    }

    [Fact]
    public void ASignedTokenVerifiesAfterARoundTripUnlessItsBytesWereChanged()
    {
        var seedKey = SeedKey.NewSignature();
        var agreement = new ConnectionAgreement
        {// No member has its default value: data that omits a member is read as another agreement.
            MaxTransmissions = 5,
            MaxBlockSize = 1_000,
            MaxStreamLength = 2_000,
            StreamBufferSize = 3_000,
            EnableBidirectionalConnection = true,
            MinimumConnectionRetentionMics = 4_000,
            TransmissionTimeout = TimeSpan.FromSeconds(9),
        };
        Assert.All(typeof(ConnectionAgreement).GetProperties().Where(x => x.CanWrite), x => Assert.NotEqual(x.GetValue(ConnectionAgreement.Default), x.GetValue(agreement)));
        var token = new CertificateToken<ConnectionAgreement>(agreement);
        Assert.True(seedKey.SignWithSalt(token, Salt));

        var bytes = TinyhandSerializer.Serialize(token);
        var restored = TinyhandSerializer.Deserialize<CertificateToken<ConnectionAgreement>>(bytes);
        Assert.NotNull(restored);
        Assert.True(restored.ValidateAndVerify(Salt));
        Assert.Equal(token.Target, restored.Target);

        Assert.True(CertificateToken<ConnectionAgreement>.TryParse(token.ConvertToString(), out var parsed, out _));
        Assert.True(parsed.ValidateAndVerify(Salt));
        Assert.True(token.Equals(parsed));

        // No byte can be changed without invalidating the token.
        for (var i = 0; i < bytes.Length; i++)
        {
            var changed = (byte[])bytes.Clone();
            changed[i] ^= 1;
            if (TinyhandSerializer.TryDeserializeObject<CertificateToken<ConnectionAgreement>>(changed, out var tampered) &&
                tampered is not null)
            {
                Assert.False(tampered.ValidateAndVerify(Salt), $"The byte at {i} is not covered.");
            }
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("{")]
    [InlineData("{A")]
    [InlineData("{A}")]
    [InlineData("AAAA}")] // No start
    [InlineData("{CAAAA}")] // The identifier of another type of token
    [InlineData("{AAAAA")] // No end
    public void MalformedTokenTextIsRejected(string text)
    {
        Assert.False(AuthenticationToken.TryParse(text, out var token, out var read));
        Assert.Null(token);
        Assert.Equal(0, read);
    }

    [Fact]
    public void TokenTextThatHoldsNilIsRejected()
    {
        var payload = FastBase64Url.EncodeToString([0xc0]); // MessagePack nil
        Assert.True(FastBase64Url.TryDecode(payload, new byte[4], out var decoded)); // The decoder accepts the text, so that the deserializer decides.
        Assert.Equal(1, decoded);

        Assert.False(AuthenticationToken.TryParse($"{{A{payload}}}", out var token, out var read));
        Assert.Null(token);
        Assert.Equal(0, read);

        Assert.False(CertificateToken<AuthenticationToken>.TryParse($"{{C{payload}}}", out var certificate, out read));
        Assert.Null(certificate);
        Assert.Equal(0, read);
    }

    [Fact]
    public void UnsignedOrForeignTokensAreNotValid()
    {
        var seedKey = SeedKey.NewSignature();
        var token = AuthenticationToken.UnsafeConstructor();
        Assert.False(token.Validate()); // Not signed
        Assert.False(token.ValidateAndVerify(0));

        Assert.True(seedKey.SignWithSalt(token, Salt));
        var text = token.ConvertToString();
        Assert.InRange(text.Length, 3, AuthenticationToken.MaxStringLength);
        Assert.True(AuthenticationToken.TryParse($" {text}/next", out var parsed, out var read));
        Assert.Equal(text.Length, read);
        Assert.True(parsed.Validate());
        Assert.True(parsed.ValidateAndVerify(Salt));
        Assert.True(token.Equals(parsed));
        Assert.False(CertificateToken<AuthenticationToken>.TryParse(text, out _, out read)); // Another type of token
        Assert.Equal(0, read);
        AssertTextForm(token, text);

        var certificate = new CertificateToken<AuthenticationToken>(token);
        Assert.False(certificate.Validate()); // Not signed
        Assert.False(certificate.ValidateAndVerify(0));

        Assert.True(seedKey.SignWithSalt(certificate, Salt));
        Assert.True(certificate.Validate());
        text = certificate.ConvertToString();
        Assert.Equal(certificate.GetStringLength(), text.Length);
        Assert.True(CertificateToken<AuthenticationToken>.TryParse(text, out var parsedCertificate, out read));
        Assert.Equal(text.Length, read);
        Assert.True(parsedCertificate.ValidateAndVerify(Salt));
        Assert.False(AuthenticationToken.TryParse(text, out _, out read));
        Assert.Equal(0, read);
        AssertTextForm(certificate, text);

        // A token with the identifier of another type is not valid, even with a correct signature.
        typeof(CertificateToken<AuthenticationToken>).GetProperty(nameof(CertificateToken<AuthenticationToken>.TokenIdentifier))!.SetValue(certificate, 'X');
        Assert.True(seedKey.SignWithSalt(certificate, Salt));
        var restored = TinyhandSerializer.Deserialize<CertificateToken<AuthenticationToken>>(TinyhandSerializer.Serialize(certificate));
        Assert.NotNull(restored);
        Assert.Equal('X', restored.TokenIdentifier);
        Assert.False(restored.Validate());
        Assert.False(restored.ValidateAndVerify(Salt));
    }

    private static void AssertSignatureCoversTheSignedMembers<T>(T token, SeedKey seedKey)
        where T : ITinyhandSerializable<T>, ISignAndVerify
    {
        Assert.True(token.Validate());
        Assert.True(token.ValidateAndVerify(Salt));
        Assert.False(token.ValidateAndVerify(Salt + 1));
        Assert.Equal(seedKey.GetSignaturePublicKey(), token.PublicKey);
        var signedMics = token.SignedMics;

        // The expected salt is the changed one, so that the signature decides.
        token.Salt = Salt + 1;
        Assert.False(token.ValidateAndVerify(Salt + 1));
        token.Salt = Salt;
        Assert.True(token.ValidateAndVerify(Salt));

        token.SignedMics = signedMics + 1;
        Assert.False(token.ValidateAndVerify(Salt));
        token.SignedMics = 0; // Not signed
        Assert.False(token.Validate());
        Assert.False(token.ValidateAndVerify(Salt));
        token.SignedMics = signedMics;
        Assert.True(token.ValidateAndVerify(Salt));

        token.PublicKey = SeedKey.NewSignature().GetSignaturePublicKey();
        Assert.False(token.ValidateAndVerify(Salt));
        token.PublicKey = seedKey.GetSignaturePublicKey();
        Assert.True(token.ValidateAndVerify(Salt));

        for (var i = 0; i < token.Signature.Length; i++)
        {
            token.Signature[i] ^= 1;
            Assert.False(token.ValidateAndVerify(Salt), $"The signature byte at {i} is not checked.");
            token.Signature[i] ^= 1;
        }

        Assert.True(token.ValidateAndVerify(Salt));
    }

    private static void AssertTextForm<T>(T token, string text)
        where T : IStringConvertible<T>
    {
        Assert.Equal(text, token.ToString());
        var destination = new char[text.Length];
        Assert.False(token.TryFormat(destination.AsSpan(0, text.Length - 1), out var written));
        Assert.Equal(0, written);
        Assert.True(token.TryFormat(destination, out written));
        Assert.Equal(text.Length, written);
        Assert.Equal(text, new string(destination));
    }
}

[TinyhandObject]
public partial class CryptoMiscAuditSeedKeyHolder
{
    [Key(0)]
    public SeedKey Key { get; set; } = SeedKey.Invalid;
}
