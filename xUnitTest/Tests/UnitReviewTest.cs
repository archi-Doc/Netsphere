// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

using System.Net;
using Arc.Threading;
using Arc.Unit;
using Microsoft.Extensions.DependencyInjection;
using Netsphere;
using Netsphere.Crypto;
using Netsphere.Logging;
using Netsphere.Stats;
using Tinyhand;
using Xunit;

namespace xUnitTest.NetsphereTest;

[Collection(NetFixtureCollection.Name)]
public class UnitReviewTest
{
    private readonly NetFixture fixture;

    public UnitReviewTest(NetFixture fixture) => this.fixture = fixture;

    [Theory]
    [InlineData(0)]
    [InlineData(80)] // Not allowed: the port is selected automatically.
    public async Task UnitsRunSideBySide(int port)
    {
        var steps = new List<string>();
        var (serverContexts, clientContexts) = (0, 0);
        var builder = new NetUnit.Builder()
            .PreConfigure(_ => steps.Add("PreConfigure"))
            .AddBuilder(new UnitBuilder().Configure(_ => steps.Add("Inner")))
            .Configure(context =>
            {
                steps.Add("Configure");
                context.AddSingleton<BasicServiceImpl>();
            })
            .ConfigureNetsphere(context => context.AddNetService<IBasicService, BasicServiceImpl>())
            .PostConfigure(_ => steps.Add("PostConfigure"));
        var seedKey = SeedKey.NewEncryption();
        var options = new NetOptions { Port = port, EnableServer = true, NodeSecretKey = seedKey.UnsafeToString(), };
        var product = builder.Build();
        Assert.Equal(["PreConfigure", "Inner", "Configure", "PostConfigure"], steps);
        var unit = product.Context.ServiceProvider.GetRequiredService<NetUnit>();
        Assert.False(unit.NetBase.IsValidNodeKey);
        await product.Run(
            options,
            true,
            x =>
            {
                Interlocked.Increment(ref serverContexts);
                return new ServerConnectionContext(x);
            },
            x =>
            {
                Interlocked.Increment(ref clientContexts);
                return new ClientConnectionContext(x);
            });

        ClientConnection? connection = default;
        try
        {
            Assert.StartsWith(NetOptions.NodeNamePrefix, unit.NetBase.NetOptions.NodeName);
            Assert.Empty(unit.NetBase.NetOptions.NodeSecretKey); // Erased
            Assert.Equal(seedKey.GetEncryptionPublicKey(), unit.NetBase.NodePublicKey);
            Assert.True(unit.NetBase.IsValidNodeKey);
            Assert.False(unit.NetBase.IsPortNumberSpecified);
            Assert.InRange(unit.NetBase.NetOptions.Port, NetConstants.MinPort, ushort.MaxValue); // MaxPort limits only the specified port.
            Assert.Null(unit.Alternative);
            Assert.NotEqual(this.fixture.NetUnit.NetBase.DefaultAgreement, unit.NetBase.DefaultAgreement);

            unit.Services.EnableNetService<IBasicService>();
            var node = new NetNode(new NetAddress(IPAddress.Loopback, (ushort)unit.NetBase.NetOptions.Port), unit.NetBase.NodePublicKey);
            connection = await this.fixture.NetUnit.NetTerminal.Connect(node, Connection.ConnectMode.NoReuse);
            Assert.NotNull(connection);
            Assert.Equal(2, await connection.GetService<IBasicService>().IncrementInt(1));
            Assert.True(serverContexts > 0);
            Assert.Equal(0, clientContexts);

            using var reverse = await unit.NetTerminal.Connect(Alternative.NetNode);
            Assert.NotNull(reverse);
            Assert.Equal(3, await reverse.GetService<IBasicService>().IncrementInt(2));
            Assert.True(clientContexts > 0);

            // The factories can be replaced.
            var factory = unit.NewServerConnectionContext;
            unit.NewServerConnectionContext = x => new ServerConnectionContext(x);
            Assert.NotSame(factory, unit.NewServerConnectionContext);
            var clientFactory = unit.NewClientConnectionContext;
            unit.NewClientConnectionContext = x => new ClientConnectionContext(x);
            Assert.NotSame(clientFactory, unit.NewClientConnectionContext);
        }
        finally
        {
            connection?.Dispose();
            await product.Terminate();
        }

        Assert.Null(await unit.NetTerminal.Connect(Alternative.NetNode));
    }

    [Fact]
    public async Task ServiceObjectsCanBeCreatedByAFactory()
    {
        var created = 0;
        var product = new NetUnit.Builder()
            .ConfigureNetsphere(context => context.AddNetService<IBasicService, BasicServiceImpl>(_ =>
            {
                Interlocked.Increment(ref created);
                return new();
            }))
            .Build();
        await product.Run(new NetOptions { EnableServer = true, }, true);
        try
        {
            var unit = product.Context.ServiceProvider.GetRequiredService<NetUnit>();
            unit.Services.EnableNetService<IBasicService>();
            var node = new NetNode(new NetAddress(IPAddress.Loopback, (ushort)unit.NetBase.NetOptions.Port), unit.NetBase.NodePublicKey);
            for (var i = 0; i < 2; i++)
            {// One object for each connection.
                using var connection = await this.fixture.NetUnit.NetTerminal.Connect(node, Connection.ConnectMode.NoReuse);
                Assert.NotNull(connection);
                Assert.Equal(2, await connection.GetService<IBasicService>().IncrementInt(1));
                Assert.Equal(3, await connection.GetService<IBasicService>().IncrementInt(2));
                Assert.Equal(i + 1, created);
            }
        }
        finally
        {
            await product.Terminate();
        }

        // The class is not a net object.
        var builder = new NetUnit.Builder().ConfigureNetsphere(context => context.AddNetService<IUnregisteredService, UnregisteredService>());
        Assert.Throws<InvalidOperationException>(() => builder.Build());
    }

    [Fact]
    public async Task AnInvalidSecretKeyIsReplaced()
    {
        var product = new NetUnit.Builder().Build();
        var netBase = product.Context.ServiceProvider.GetRequiredService<NetBase>();
        await product.Run(new NetOptions { NodeSecretKey = "invalid", NodeName = "Name", }, false);
        try
        {
            Assert.True(netBase.IsValidNodeKey);
            Assert.True(netBase.NodePublicKey.IsValid);
            Assert.Equal("Name", netBase.NetOptions.NodeName);
            Assert.Empty(netBase.NetOptions.NodeSecretKey);

            // Any seed has an encryption key.
            var next = SeedKey.NewSignature();
            netBase.SetOptions(new NetOptions { NodeSecretKey = next.UnsafeToString(), });
            Assert.Equal(next.GetEncryptionPublicKey(), netBase.NodePublicKey);
            Assert.Equal(next, TinyhandSerializer.Deserialize<SeedKey>(netBase.SerializeNodePrivateKey()));

            next.Clear();
            Assert.False(netBase.SetNodeSeedKey(next));
            Assert.False(netBase.IsValidNodeKey);
            Assert.False(netBase.NodePublicKey.IsValid);
        }
        finally
        {
            await product.Terminate();
        }
    }

    [Fact]
    public async Task OptionsAreAppliedToAUnitThatWasCreatedBefore()
    {
        var product = new NetUnit.Builder().Build();
        var unit = product.Context.ServiceProvider.GetRequiredService<NetUnit>();
        var control = unit.NetStats.NodeControl;
        Assert.False(control.TryGetUncheckedLifelineNode(out _));

        var publicKey = SeedKey.NewEncryption().GetEncryptionPublicKey();
        var first = new NetNode(new NetAddress(IPAddress.Loopback, 2000), publicKey);
        var second = new NetNode(new NetAddress(IPAddress.Loopback, 2001), publicKey);
        await product.Run(new NetOptions { NodeList = $"{first}, invalid,{second},{first}", }, false);
        try
        {
            var nodes = new HashSet<NetNode>();
            while (control.TryGetUncheckedLifelineNode(out var node))
            {
                Assert.True(nodes.Add(node));
                control.ReportLifelineNodeConnection(node, ConnectionResult.Success);
            }

            Assert.Equal([first, second], nodes.OrderBy(x => x.Address.Port));
            Assert.Equal(2, control.CountLinfelineOnline);

            // The diagnostic terminal is not started here, because its port is used by the fixture.
            Assert.Null(unit.Alternative);
            unit.InitializeAlternative();
            Assert.Null(unit.Alternative);
            unit.NetBase.NetOptions.EnableAlternative = true;
            unit.InitializeAlternative();
            var alternative = unit.Alternative;
            Assert.NotNull(alternative);
            Assert.True(alternative.IsAlternative);
            unit.InitializeAlternative();
            Assert.Same(alternative, unit.Alternative);
        }
        finally
        {
            await product.Terminate();
        }
    }

    [Fact]
    public async Task LogEventsAreWrittenToOneFilePerId()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, $"logs-{Guid.NewGuid():N}");
        var services = this.fixture.NetUnit.ServiceProvider;
        var logUnit = services.GetRequiredService<LogUnit>();
        var options = new IdFileLoggerOptions { FilePath = Path.Combine(directory, "log.txt"), MaxStreamCapacity = 2, MaxQueueLength = 4, };
        var logger = new IdFileLogger<IdFileLoggerOptions>(services.GetRequiredService<ExecutionRoot>(), logUnit, logUnit.RootLogService, options);
        try
        {
            Output(1, "first");
            Output(2, "second");
            await logger.FlushAsync(false);
            Assert.Contains("first", Read(1));
            Assert.Contains("second", Read(2));

            // The file of the least recently used id is deleted.
            Output(1, "third");
            Output(0x3a, "fourth");
            await logger.FlushAsync(false);
            Assert.Contains("first", Read(1));
            Assert.Contains("third", Read(1));
            Assert.Contains("fourth", Read(0x3a));
            Assert.False(File.Exists(GetPath(2)));

            // Events that do not fit into the queue are dropped.
            for (var i = 0; i < 10; i++)
            {
                Output(1, $"queue {i}");
            }

            await logger.FlushAsync(true);
            Assert.Contains("queue 0", Read(1));
            Assert.InRange(Read(1).Split("queue").Length - 1, 4, 9);
        }
        finally
        {
            Directory.Delete(directory, true);
        }

        string GetPath(int id) => Path.Combine(directory, $"log{id:X4}.txt");

        string Read(int id) => File.ReadAllText(GetPath(id));

        void Output(long id, string message)
            => logger.Output(new(logUnit.RootLogService, typeof(UnitReviewTest), LogLevel.Information, id, message));
    }

    [Fact]
    public async Task ALogFileNameWithoutDirectoryIsInTheCurrentDirectory()
    {
        var name = $"log-{Guid.NewGuid():N}-";
        var services = this.fixture.NetUnit.ServiceProvider;
        var logUnit = services.GetRequiredService<LogUnit>();
        var logger = new IdFileLogger<IdFileLoggerOptions>(services.GetRequiredService<ExecutionRoot>(), logUnit, logUnit.RootLogService, new() { FilePath = name, });
        var path = Path.Combine(Directory.GetCurrentDirectory(), $"{name}0005");
        try
        {
            logger.Output(new(logUnit.RootLogService, typeof(UnitReviewTest), LogLevel.Information, 5, "message"));
            await logger.FlushAsync(true);
            Assert.Contains("message", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private interface IUnregisteredService : INetService;

    private sealed class UnregisteredService : IUnregisteredService;
}
