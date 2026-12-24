// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

#pragma warning disable SA1204
#pragma warning disable SA1210 // Using directives should be ordered alphabetically by namespace

global using System.Net;
global using Arc;
global using Arc.Collections;
global using Arc.Crypto;
global using Arc.Threading;
global using Arc.Unit;
global using BigMachines;
global using Tinyhand;
global using ValueLink;
using Microsoft.Extensions.DependencyInjection;
using Netsphere.Core;
using Netsphere.Logging;
using Netsphere.Machines;
using Netsphere.Misc;
using Netsphere.Packet;
using Netsphere.Relay;
using Netsphere.Responder;
using Netsphere.Service;
using Netsphere.Stats;

namespace Netsphere;

/// <summary>
/// Provides the network functions of an application. Build it with <see cref="Builder"/>, start it with <see cref="Product.Run"/>, and stop it with <see cref="Product.Terminate"/>.
/// </summary>
/// <example>
/// <code>
/// var unit = new NetUnit.Builder().Build();
/// await unit.Run(new NetOptions(), allowUnsafeConnection: false);
///
/// var terminal = unit.Context.ServiceProvider.GetRequiredService&lt;NetTerminal&gt;();
/// using (var connection = await terminal.Connect(node))
/// {
///     if (connection is not null)
///     {
///         var service = connection.GetService&lt;ITestService&gt;();
///         var sum = await service.Sum(1, 2);
///     }
/// }
///
/// await unit.Terminate();
/// </code>
/// </example>
public class NetUnit : UnitBase, IUnitPreparable, IUnitExecutable
{
    #region Builder

    /// <summary>
    /// Configures an application with network functions and creates its <see cref="Product"/> with <c>Build()</c>.
    /// </summary>
    /// <remarks>Classes marked with <see cref="NetObjectAttribute"/> are registered automatically if their assembly is loaded. Otherwise use <see cref="ConfigureNetsphere"/>.</remarks>
    public class Builder : UnitBuilder<Product>
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="Builder"/> class. It registers all services of the library.
        /// </summary>
        public Builder()
            : base()
        {
            this.Configure(context =>
            {
                // Main services
                context.AddSingleton<NetOptions>();
                context.AddSingleton<NetUnit>();
                context.AddSingleton<NetBase>();
                // context.AddSingleton<EssentialAddress>();
                context.AddSingleton<NodeControl>();
                context.AddSingleton<NetStats>();
                context.AddSingleton<NtpCorrection>();
                context.AddSingleton<NetTerminal>();
                context.AddSingleton<ServiceControl>();
                // context.AddSingleton<RobustConnection.Factory>();
                context.TryAddSingleton<IRelayControl, NoRelayControl>();
                context.AddSingleton<ClockHand>();

                // Stream logger
                context.Services.Add(ServiceDescriptor.Singleton(typeof(IdFileLogger<>), typeof(IdFileLoggerFactory<>)));
                context.TryAddSingleton<IdFileLoggerOptions>();

                // Machines
                context.AddTransient<NtpMachine>();
                // context.AddTransient<NetStatsMachine>();

                var customContext = context.GetCustomContext<NetsphereUnitContext>();
                foreach (var x in this.actions)
                {
                    x(customContext);
                }
            });
        }

        /// <summary>
        /// Registers implementations of network services explicitly. Classes marked with <see cref="NetObjectAttribute"/> in loaded assemblies are registered without it.
        /// </summary>
        /// <param name="delegate">Calls <see cref="INetsphereUnitContext.AddNetService{TNetService, TNetObject}()"/> for each service.</param>
        /// <returns>This builder.</returns>
        public Builder ConfigureNetsphere(Action<INetsphereUnitContext> @delegate)
        {
            this.actions.Add(@delegate);
            return this;
        }

        /// <summary>
        /// Adds a builder whose configuration is applied before this one.
        /// </summary>
        /// <param name="unitBuilder">The builder.</param>
        /// <returns>This builder.</returns>
        public new Builder AddBuilder(UnitBuilder unitBuilder)
        {
            base.AddBuilder(unitBuilder);
            return this;
        }

        /// <summary>
        /// Adds a delegate that runs before the services are configured, for example to read command-line arguments.
        /// </summary>
        /// <param name="delegate">The delegate.</param>
        /// <returns>This builder.</returns>
        public new Builder PreConfigure(Action<IUnitPreConfigurationContext> @delegate)
        {
            base.PreConfigure(@delegate);
            return this;
        }

        /// <summary>
        /// Adds a delegate that registers application services, commands, and log outputs.
        /// </summary>
        /// <param name="configureDelegate">The delegate.</param>
        /// <returns>This builder.</returns>
        public new Builder Configure(Action<IUnitConfigurationContext> configureDelegate)
        {
            base.Configure(configureDelegate);
            return this;
        }

        /// <summary>
        /// Adds a delegate that sets options after the service provider has been created.
        /// </summary>
        /// <param name="delegate">The delegate.</param>
        /// <returns>This builder.</returns>
        public new Builder PostConfigure(Action<IUnitPostConfigurationContext> @delegate)
        {
            base.PostConfigure(@delegate);
            return this;
        }

        private readonly List<Action<INetsphereUnitContext>> actions = new();
    }

    #endregion

    #region Product

    /// <summary>
    /// Starts and stops the node, and provides access to all services with <c>Context.ServiceProvider</c>.
    /// </summary>
    public class Product : UnitProduct
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="Product"/> class. <see cref="Builder"/> creates it.
        /// </summary>
        /// <param name="context">The unit context.</param>
        public Product(UnitContext context)
            : base(context)
        {
        }

        /// <summary>
        /// Starts the node. The returned task completes when the node is running; it does not wait for the end of the application.
        /// </summary>
        /// <param name="options">The options of the node.</param>
        /// <param name="allowUnsafeConnection">Whether public keys may be exchanged without verification. Specify <see langword="false"/> in production. See <see cref="NetBase.AllowUnsafeConnection"/>.</param>
        /// <param name="newServerConnectionContext">Creates the context of each server connection, or <see langword="null"/> for <see cref="ServerConnectionContext"/>.</param>
        /// <param name="newClientConnectionContext">Creates the context of each client connection, or <see langword="null"/> for <see cref="ClientConnectionContext"/>.</param>
        /// <returns>A task that completes when the node is running.</returns>
        public async Task Run(NetOptions options, bool allowUnsafeConnection, Func<ServerConnection, ServerConnectionContext>? newServerConnectionContext = null, Func<ClientConnection, ClientConnectionContext>? newClientConnectionContext = null)
        {
            var netBase = this.Context.ServiceProvider.GetRequiredService<NetBase>();
            netBase.SetOptions(options);
            netBase.AllowUnsafeConnection = allowUnsafeConnection;

            if (newServerConnectionContext is not null)
            {
                netBase.NewServerConnectionContext = newServerConnectionContext;
            }

            if (newClientConnectionContext is not null)
            {
                netBase.NewClientConnectionContext = newClientConnectionContext;
            }

            var unit = this.Context.ServiceProvider.GetRequiredService<NetUnit>();
            unit.InitializeAlternative(); // The unit may have been created before the options were set.
            await this.Context.SendPrepareAsync().ConfigureAwait(false);
            await this.Context.SendStartAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Closes all connections and stops the node. Call it once before the application ends.
        /// </summary>
        /// <returns>A task that completes when the node has stopped.</returns>
        public Task Terminate()
            => this.Context.SendTerminateAsync();
    }

    #endregion

    private class IntervalTask : TaskCore<IntervalTask>
    {
        public IntervalTask(ExecutionGroup parent, NetUnit netUnit)
            : base(parent, Process, ExecutionCoreOptions.DelayedStart)
        {
            this.unit = netUnit;
        }

        private static async Task Process(IntervalTask core)
        {
            while (await core.TryDelay(1_000).ConfigureAwait(false))
            {
                try
                {
                    await core.unit.NetTerminal.IntervalTask(core.CancellationToken);
                    if (core.unit.Alternative is { } alternative)
                    {
                        await alternative.IntervalTask(core.CancellationToken);
                    }

                    core.unit.NetStats.Update(core.unit.NetTerminal.IncomingCircuit);
                }
                catch (Exception ex) when (!core.CancellationToken.IsCancellationRequested)
                {// One failed pass must not stop connection, relay, and statistics maintenance permanently.
                    core.unit.NetBase.LogService.GetLogger<NetUnit>().GetWriter(LogLevel.Error)?.Write(ex.ToString());
                }
            }
        }

        private readonly NetUnit unit;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="NetUnit"/> class. The service provider creates it.
    /// </summary>
    /// <param name="context">The unit context.</param>
    /// <param name="logUnit">The logging unit.</param>
    /// <param name="netBase">The options and keys of this node.</param>
    /// <param name="netStats">The address statistics.</param>
    /// <param name="netTerminal">The terminal.</param>
    /// <param name="relayControl">The rules for providing relays.</param>
    public NetUnit(UnitContext context, LogUnit logUnit, NetBase netBase, NetStats netStats, NetTerminal netTerminal, IRelayControl relayControl)
        : base(context)
    {
        this.unitContext = context;
        this.logUnit = logUnit;
        this.ServiceProvider = context.ServiceProvider;
        this.NetBase = netBase;
        this.NetStats = netStats;
        this.Responders = new();
        var netsphereContext = context.ServiceProvider.GetRequiredService<NetsphereUnitContext>();
        this.Services = new(netsphereContext);

        this.NetTerminal = netTerminal;
        this.NetTerminal.Initialize(this.Responders, this.Services, false);
        this.InitializeAlternative();
    }

    #region FieldAndProperty

    /// <summary>
    /// Gets the options and keys of this node.
    /// </summary>
    public NetBase NetBase { get; }

    /// <summary>
    /// Gets the observed addresses of this node.
    /// </summary>
    public NetStats NetStats { get; }

    /// <summary>
    /// Gets the handlers of block requests.
    /// </summary>
    public ResponderControl Responders { get; }

    /// <summary>
    /// Gets the services that are enabled for new connections.
    /// </summary>
    public ServiceControl Services { get; }

    /// <summary>
    /// Gets the terminal, which connects to other nodes.
    /// </summary>
    public NetTerminal NetTerminal { get; }

    /// <summary>
    /// Gets the diagnostic terminal, or <see langword="null"/> unless <see cref="NetOptions.EnableAlternative"/> is <see langword="true"/>.
    /// </summary>
    public NetTerminal? Alternative { get; private set; }

    /// <summary>
    /// Gets or sets the function that creates the context of each server connection.
    /// </summary>
    public Func<ServerConnection, ServerConnectionContext> NewServerConnectionContext
    {
        get => this.NetBase.NewServerConnectionContext;
        set => this.NetBase.NewServerConnectionContext = value;
    }

    /// <summary>
    /// Gets or sets the function that creates the context of each client connection.
    /// </summary>
    public Func<ClientConnection, ClientConnectionContext> NewClientConnectionContext
    {
        get => this.NetBase.NewClientConnectionContext;
        set => this.NetBase.NewClientConnectionContext = value;
    }

    internal IServiceProvider ServiceProvider { get; }

    private readonly UnitContext unitContext;
    private readonly LogUnit logUnit;
    private IntervalTask? intervalTask;

    #endregion

    async Task IUnitPreparable.PrepareAsync(UnitContext unitContext, CancellationToken cancellationToken)
    {
        this.NetStats.NodeControl.LoadNodeList(); // The options may have been set after NodeControl was created.
    }

#pragma warning disable CS0162

    /// <summary>
    /// Routes low-level packet logs to an output. It has no effect unless the library was built with low-level logging.
    /// </summary>
    /// <typeparam name="TOutput">The log output.</typeparam>
    /// <param name="context">The resolver context.</param>
    public static void LowLevelLoggerResolver<TOutput>(LogOutputResolverContext context)
        where TOutput : ILogOutput
    {
        if (!NetConstants.LogLowLevelNet)
        {
            return;
        }

        if (context.LogSourceType == typeof(AckBuffer) ||
            context.LogSourceType == typeof(ClientConnection) ||
            context.LogSourceType == typeof(ServerConnection) ||
            context.LogSourceType == typeof(PacketTerminal) ||
            context.LogSourceType == typeof(NetSender) ||
            context.LogSourceType == typeof(NetSocket) ||
            context.LogSourceType == typeof(CubicCongestionControl) ||
            context.LogSourceType == typeof(NoCongestionControl))
        {
            context.SetOutput<TOutput>();
        }
    }

    async Task IUnitExecutable.StartAsync(UnitContext unitContext, CancellationToken cancellationToken)
    {
        this.intervalTask ??= new(this.NetTerminal.ExecutionGroup, this);
        this.intervalTask.SendSignal(ExecutionSignal.Start);
    }

    async Task IUnitExecutable.StopAsync(UnitContext unitContext, CancellationToken cancellationToken)
    {
    }

    async Task IUnitExecutable.TerminateAsync(UnitContext unitContext, CancellationToken cancellationToken)
    {
        this.intervalTask?.RequestTermination();
    }

    internal void InitializeAlternative()
    {
        if (this.Alternative is null && this.NetBase.NetOptions.EnableAlternative)
        {// For debugging
            this.Alternative = new(this.unitContext, this.logUnit, this.NetBase, this.NetStats, CertificateRelayControl.Instance);
            this.Alternative.Initialize(this.Responders, this.Services, true);
        }
    }
}
