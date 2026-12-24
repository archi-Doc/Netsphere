// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Crypto;

/// <summary>
/// Specifies whether key material is intended for encryption or signing.
/// </summary>
public enum KeyOrientation
{
    /// <summary>
    /// The purpose is not specified. The text form of the key has no public key.
    /// </summary>
    NotSpecified,

    /// <summary>
    /// The key is used for encryption, such as a node key.
    /// </summary>
    Encryption,

    /// <summary>
    /// The key is used for signatures, such as the key of a user.
    /// </summary>
    Signature,
}
