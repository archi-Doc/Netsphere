// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere;

/// <summary>
/// Identifies the outcome of a version update request.
/// </summary>
public enum UpdateVersionResult : byte
{
    /// <summary>
    /// The version information was updated.
    /// </summary>
    Success,

    /// <summary>
    /// The request could not be deserialized.
    /// </summary>
    DeserializationFailed,

    /// <summary>
    /// The application id does not match.
    /// </summary>
    WrongVersionIdentifier,

    /// <summary>
    /// The signer is not permitted to update.
    /// </summary>
    WrongPublicKey,

    /// <summary>
    /// The signature is not valid.
    /// </summary>
    WrongSignature,

    /// <summary>
    /// The server already has the same or a newer version.
    /// </summary>
    OldMics,

    /// <summary>
    /// The time of the version is in the future.
    /// </summary>
    FutureMics,
}
