// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

namespace Netsphere.Misc;

/// <summary>
/// Carries sample values for block transmission tests.
/// </summary>
[TinyhandObject]
public partial class TestBlock : IEquatable<TestBlock>
{
    /// <summary>
    /// The default size of <see cref="Data"/> in bytes.
    /// </summary>
    public const int DataMax = 4_000_000;

    /// <summary>
    /// Creates a block with sample values.
    /// </summary>
    /// <param name="size">The size of <see cref="Data"/> in bytes.</param>
    /// <returns>The block.</returns>
    public static TestBlock Create(int size = DataMax)
    {
        size = size < DataMax ? size : DataMax;

        var testBlock = new TestBlock();
        testBlock.N = 10;
        testBlock.Message = "Test message";
        testBlock.Data = new byte[size];
        for (var n = 0; n < testBlock.Data.Length; n++)
        {
            testBlock.Data[n] = (byte)n;
        }

        return testBlock;
    }

    /// <summary>
    /// Gets or sets a sample number.
    /// </summary>
    [Key(0)]
    public int N { get; set; }

    /// <summary>
    /// Gets or sets a sample text.
    /// </summary>
    [Key(1)]
    public string Message { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the sample data.
    /// </summary>
    [Key(2)]
    public byte[] Data { get; set; } = Array.Empty<byte>();

    /// <inheritdoc/>
    public override string ToString()
        => $"TestBlock: {this.N}, {this.Message}, Size:{this.Data.Length}, Hash:{Arc.Crypto.FarmHash.Hash64(this.Data).To4Hex()}";

    /// <inheritdoc/>
    public bool Equals(TestBlock? other)
    {
        if (other is null)
        {
            return false;
        }

        return this.N == other.N &&
            this.Message == other.Message &&
            this.Data.SequenceEqual(other.Data);
    }
}
