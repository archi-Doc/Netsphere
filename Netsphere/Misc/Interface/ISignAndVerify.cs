// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere.Crypto;

namespace Netsphere;

/// <summary>
/// Defines signing data, signature metadata, and validation for an object.
/// </summary>
public interface ISignAndVerify : IValidatable
{
    /// <summary>
    /// Gets or sets the public key of the signer. It is set when the object is signed.
    /// </summary>
    SignaturePublicKey PublicKey { get; set; }

    /// <summary>
    /// Gets or sets the signature. Exclude this member from the signed data, for example with <c>[Key(n, Level = TinyhandWriter.DefaultSignatureLevel + 1)]</c>.
    /// </summary>
    byte[] Signature { get; set; }

    /// <summary>
    /// Gets or sets the time of signing (<see cref="Mics.FastCorrected"/>).
    /// </summary>
    long SignedMics { get; set; }

    /// <summary>
    /// Gets or sets a value that binds the signature to one direction of a connection (<see cref="Connection.SignWithSalt{T}(T, SeedKey)"/>), which prevents the reuse of the object on another connection, and by the peer on the same connection.
    /// </summary>
    ulong Salt { get; set; }
}
