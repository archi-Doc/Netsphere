// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere.Core;
using Netsphere.Misc;

namespace Netsphere.Responder;

/// <summary>
/// Echoes a test block for transmission checks.
/// </summary>
public class TestBlockResponder : SyncResponder<TestBlock, TestBlock>
{
    /// <summary>
    /// A shared instance.
    /// </summary>
    public static readonly INetResponder Instance = new TestBlockResponder();

    /// <inheritdoc/>
    public override NetResultAndValue<TestBlock> RespondSync(TestBlock value)
        => new(NetResult.Success, value);
}
