// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere;

/// <summary>
/// Configures Netsphere source generation for a type.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = true)]
public sealed class NetsphereGeneratorOptionAttribute : Attribute
{
    /// <summary>
    /// Gets or sets a value indicating whether to attach a debugger to the source generator.
    /// </summary>
    public bool AttachDebugger { get; set; } = false;

    /// <summary>
    /// Gets or sets a value indicating whether to write the generated code to files in the folder <c>Generated</c>.
    /// </summary>
    public bool GenerateToFile { get; set; } = false;

    /// <summary>
    /// Gets or sets the namespace of the generated initializer.
    /// </summary>
    public string? CustomNamespace { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether services are registered by a module initializer. The default is <see langword="true"/>.
    /// </summary>
    public bool UseModuleInitializer { get; set; } = true;

    /// <summary>
    /// Initializes a new instance of the <see cref="NetsphereGeneratorOptionAttribute"/> class.
    /// </summary>
    public NetsphereGeneratorOptionAttribute()
    {
    }
}
