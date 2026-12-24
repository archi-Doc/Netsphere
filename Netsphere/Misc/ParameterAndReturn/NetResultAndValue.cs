// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Netsphere;

/// <summary>
/// Combines a result with a value. As the return type of a service method, it lets the caller distinguish a failure from a default value.
/// </summary>
/// <typeparam name="TValue">The type of the value.</typeparam>
public readonly record struct NetResultAndValue<TValue>
{
    /// <summary>
    /// Initializes a new instance of the <see cref="NetResultAndValue{TValue}"/> struct.
    /// </summary>
    /// <param name="result">The result.</param>
    /// <param name="value">The value.</param>
    public NetResultAndValue(NetResult result, TValue value)
    {
        this.Result = result;
        this.Value = value;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="NetResultAndValue{TValue}"/> struct without a value.
    /// </summary>
    /// <param name="result">The result.</param>
    public NetResultAndValue(NetResult result)
    {
        this.Result = result;
        if (typeof(TValue) == typeof(NetResult))
        {
            this.Value = Unsafe.As<NetResult, TValue>(ref result);
        }
        else
        {
            this.Value = default;
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="NetResultAndValue{TValue}"/> struct with <see cref="NetResult.Success"/>.
    /// </summary>
    /// <param name="value">The value.</param>
    public NetResultAndValue(TValue value)
    {
        this.Result = NetResult.Success;
        this.Value = value;
    }

    /// <summary>
    /// Gets a value indicating whether the result is an error.
    /// </summary>
    public bool IsFailure => this.Result.IsFailure;

    /// <summary>
    /// Gets a value indicating whether the result is <see cref="NetResult.Success"/> or <see cref="NetResult.Completed"/>. The value can still be <see langword="null"/>.
    /// </summary>
    public bool IsSuccess => this.Result.IsSuccess;

    /// <summary>
    /// Gets a value indicating whether the value is not <see langword="null"/>.
    /// </summary>
    [MemberNotNullWhen(true, nameof(Value))]
    public bool IsValid => this.Value is not null;

    /// <summary>
    /// Gets a value indicating whether the result is a success and the value is not <see langword="null"/>.
    /// </summary>
    [MemberNotNullWhen(true, nameof(Value))]
    public bool IsSuccessAndValid => this.Result.IsSuccess && this.Value is not null;

    /// <summary>
    /// The result.
    /// </summary>
    public readonly NetResult Result;

    /// <summary>
    /// The value. It is meaningful only if <see cref="IsSuccess"/> is <see langword="true"/>.
    /// </summary>
    public readonly TValue? Value;

    /// <inheritdoc/>
    public override string ToString()
        => $"{{ Result = {this.Result.ToString()}, Value = {this.Value?.ToString()}}}";
}
