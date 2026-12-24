// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere.Crypto;

namespace Netsphere;

/// <summary>
/// Defines content validation and signature verification.
/// </summary>
public interface IVerifiable : IValidatable
{
    /// <summary>
    /// Gets the public key of the signer.
    /// </summary>
    SignaturePublicKey PublicKey { get; }

    /// <summary>
    /// Gets the signature.
    /// </summary>
    byte[] Signature { get; }
}
