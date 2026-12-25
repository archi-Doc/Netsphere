// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// Replaces the request with the type and the value of each argument of the attribute.
/// </summary>
public class ArgumentTypeFilter : IServiceFilter
{
    private string arguments = "No arguments";

    public async Task Invoke(TransmissionContext context, Func<TransmissionContext, Task> invoker)
    {
        if (NetHelper.TrySerialize(this.arguments, out var rentMemory))
        {
            context.RentMemory.Return();
            context.RentMemory = rentMemory;
        }

        await invoker(context).ConfigureAwait(false);
    }

    public void SetArguments(object[] args)
        => this.arguments = string.Join(", ", args.Select(x => FormattableString.Invariant($"{x?.GetType().Name} {x}")));
}
