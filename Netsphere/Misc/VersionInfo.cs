// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Version;

/// <summary>
/// Describes a version kind, version number, and release timestamp.
/// </summary>
[TinyhandObject]
public sealed partial record class VersionInfo
{
    /// <summary>
    /// Initializes a new instance of the <see cref="VersionInfo"/> class. It is used by the deserializer.
    /// </summary>
    public VersionInfo()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="VersionInfo"/> class. It has the specified values.
    /// </summary>
    /// <param name="versionIdentifier">The id of the application.</param>
    /// <param name="versionKind">The kind of version.</param>
    /// <param name="versionMics">The time of the release in microseconds.</param>
    /// <param name="versionInt">The version number.</param>
    public VersionInfo(int versionIdentifier, Kind versionKind, long versionMics, int versionInt)
    {
        this.VersionIdentifier = versionIdentifier;
        this.VersionKind = versionKind;
        this.VersionMics = versionMics;
        this.VersionInt = versionInt;
    }

    /// <summary>
    /// Identifies the category of version information.
    /// </summary>
    public enum Kind : byte
    {
        /// <summary>
        /// A development version.
        /// </summary>
        Development,

        /// <summary>
        /// A release version.
        /// </summary>
        Release,
    }

    /// <summary>
    /// Gets the id of the application.
    /// </summary>
    [Key(0)]
    public int VersionIdentifier { get; private set; }

    /// <summary>
    /// Gets the kind of version.
    /// </summary>
    [Key(1)]
    public Kind VersionKind { get; private set; }

    /// <summary>
    /// Gets the time of the release in microseconds. Newer versions have a greater value.
    /// </summary>
    [Key(2)]
    public long VersionMics { get; private set; }

    /// <summary>
    /// Gets the version number.
    /// </summary>
    [Key(3)]
    public int VersionInt { get; private set; }
}
