// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using Netsphere;
using Xunit;

namespace xUnitTest.NetsphereTest;

[Collection(NetFixtureCollection.Name)]
public class FilterTest
{
    public FilterTest(NetFixture netFixture)
    {
        this.NetFixture = netFixture;
    }

    [Fact]
    public async Task Test1()
    {
        using (var connection = (await this.NetUnit.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse))!)
        {
            connection.IsNotNull();

            var service = connection.GetService<IFilterTestService>();
            var r = await service.NoFilter(1);
            r.Is(1);

            r = await service.Increment(2);
            r.Is(3);

            r = await service.Multiply2(3);
            r.Is(6);

            r = await service.Multiply3(3);
            r.Is(9);

            r = await service.IncrementAndMultiply2(4);
            r.Is(10);

            r = await service.Multiply2AndIncrement(5);
            r.Is(11);
        }
    }

    [Fact]
    public async Task ArgumentsKeepTheirTypes()
    {// The generated code repeated the literals without their types, so a filter that casts an argument to long, byte, float or an enumeration failed.
        using var connection = await this.NetUnit.NetTerminal.Connect(Alternative.NetNode, Connection.ConnectMode.NoReuse);
        Assert.NotNull(connection);
        var service = connection.GetService<IFilterTestService>();
        Assert.Equal(
            "Int32 1, Int64 -2, UInt32 3, UInt64 4, Byte 5, SByte -6, Int16 -7, UInt16 8, Single 1.5, Double 2.5, Double 9, DayOfWeek Friday, Char c, String text, Boolean True",
            await service.GetArguments("request").WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));

        // SetArguments() is not called without arguments.
        Assert.Equal("No arguments", await service.GetNullArguments("request").WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Test1Reuse()
    {
        using (var connection = await this.NetUnit.NetTerminal.Connect(Alternative.NetNode))
        {
            Assert.NotNull(connection);
            if (connection is null)
            {
                return;
            }

            var service = connection.GetService<IFilterTestService>();
            var r = await service.NoFilter(1);
            r.Is(1);

            r = await service.Increment(2);
            r.Is(3);

            r = await service.Multiply2(3);
            r.Is(6);

            r = await service.Multiply3(3);
            r.Is(9);

            r = await service.IncrementAndMultiply2(4);
            r.Is(10);

            r = await service.Multiply2AndIncrement(5);
            r.Is(11);
        }
    }

    public NetFixture NetFixture { get; }

    public NetUnit NetUnit => this.NetFixture.NetUnit;
}
