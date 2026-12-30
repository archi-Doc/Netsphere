# Netsphere

[![NuGet](https://img.shields.io/nuget/v/Netsphere)](https://www.nuget.org/packages/Netsphere)
![Build and Test](https://github.com/archi-Doc/Netsphere/workflows/Build%20and%20Test/badge.svg)

Netsphere is a UDP network library for .NET. You declare a service as a C# interface, and a source generator creates the client proxy and the server dispatcher. Connections are encrypted, and delivery is reliable.

- **RPC**: call asynchronous methods of another node. [Tinyhand](https://github.com/archi-Doc/Tinyhand) serializes arguments and results.
- **Streams**: transfer large data in either direction without loading it into memory.
- **Bidirectional connections**: a server can call services of a connected client.
- **Identity**: public keys identify nodes, and signatures authenticate clients.
- **Relays**: optional relay circuits hide the address of a node, or make a node reachable that cannot accept connections.
- **Efficiency**: connections are shared, buffers are pooled, and few objects are allocated.

## Contents

- [Quick start](#quick-start)
- [Concepts](#concepts)
- [Services](#services): [method forms](#method-forms), [implementation](#implementation), [filters](#filters), [ResponseChannel](#responsechannel)
- [Streams](#streams)
- [Connections](#connections): [lifetime](#lifetime), [timeouts and cancellation](#timeouts-and-cancellation), [bidirectional connections](#bidirectional-connections)
- [Blocks and responders](#blocks-and-responders)
- [Options and limits](#options-and-limits)
- [Identity and security](#identity-and-security)
- [Relays](#relays)
- [Utilities](#utilities)
- [Cautions](#cautions): [memory ownership](#memory-ownership), [concurrency](#concurrency), [compatibility](#compatibility)
- [Results](#results)
- [Troubleshooting](#troubleshooting)
- [Repository](#repository)

## Quick start

Netsphere requires .NET 11. Add the package to the projects that declare or implement services. It includes the source generator.

```shell
dotnet add package Netsphere
```

### 1. Declare the service

Put the interface into a class library that both the server and the client reference.

```csharp
using Netsphere;

namespace Example;

[NetService]
public interface ICalculator : INetService
{
    Task<NetResultAndValue<int>> Divide(int x, int y);
}
```

### 2. Implement it on the server

```csharp
using System.Net;
using Example;
using Microsoft.Extensions.DependencyInjection;
using Netsphere;

var unit = new NetUnit.Builder().Build();
var netUnit = unit.Context.ServiceProvider.GetRequiredService<NetUnit>();
netUnit.Services.EnableNetService<ICalculator>(); // No service is enabled by default.

var options = new NetOptions { Port = 1981, EnableServer = true };
await unit.Run(options, allowUnsafeConnection: false); // Returns when the server is running.

var node = new NetNode(new NetAddress(IPAddress.Loopback, 1981), netUnit.NetBase.NodePublicKey);
Console.WriteLine(node); // 127.0.0.1:1981(e!...)
Console.WriteLine("Press Enter to stop.");
Console.ReadLine();

await unit.Terminate();

[NetObject]
public class Calculator : ICalculator
{
    public async Task<NetResultAndValue<int>> Divide(int x, int y)
    {
        if (y == 0)
        {
            return new(NetResult.InvalidData);
        }

        return new(x / y);
    }
}
```

### 3. Call it from the client

Pass the text printed by the server as an argument, in quotation marks.

```csharp
using Example;
using Microsoft.Extensions.DependencyInjection;
using Netsphere;

if (args.Length == 0 || !NetNode.TryParse(args[0], out var node, out _))
{
    Console.WriteLine("Specify the node printed by the server.");
    return;
}

var unit = new NetUnit.Builder().Build();
await unit.Run(new NetOptions(), allowUnsafeConnection: false);

var terminal = unit.Context.ServiceProvider.GetRequiredService<NetTerminal>();
using (var connection = await terminal.Connect(node))
{
    if (connection is null)
    {
        Console.WriteLine("Could not connect.");
    }
    else
    {
        var calculator = connection.GetService<ICalculator>();
        var response = await calculator.Divide(10, 2);
        Console.WriteLine($"{response.Result}: {response.Value}"); // Success: 5
    }
}

await unit.Terminate();
```

The server in this example has a new key after each start. A real server keeps its key; see [Identity and security](#identity-and-security).

### Checklist

1. Declare an interface with `[NetService]` that inherits `INetService`, and use the supported [method forms](#method-forms).
2. Implement it in a class with `[NetObject]`.
3. Enable the service on the server, and set the [limits](#connectionagreement) if it uses streams, large data, or long operations. Do both before `Run`.
4. Start the server with `EnableServer = true` and a fixed `Port`.
5. On the client, check that `Connect` did not return `null`, check the result of each call, and dispose the connection.
6. Call `Terminate` before the application ends.

## Concepts

| Type | Purpose | How to get it |
| --- | --- | --- |
| `NetUnit.Builder` | Configures the application, including dependency injection | `new NetUnit.Builder()` |
| `NetUnit` | The network functions of a node | `unit.Context.ServiceProvider` or constructor injection |
| `NetTerminal` | Connects to other nodes and accepts connections | As above, or `netUnit.NetTerminal` |
| `NetBase` | Options, keys, and default limits of the node | As above, or `netUnit.NetBase` |
| `NetNode` | Address and public key of a node | `NetNode.TryParse(text, out var node, out _)` or `new NetNode(address, publicKey)` |
| `ClientConnection` | The side that connected; calls services | `await terminal.Connect(node)` |
| `ServerConnection` | The side that accepted | `TransmissionContext.Current.ServerConnection` |
| `TransmissionContext` | The request that a service method is handling | `TransmissionContext.Current` |
| `ConnectionAgreement` | The limits of a connection | `connection.Agreement`, `netBase.DefaultAgreement` |
| `NetResult` | The result of an operation | [Results](#results) |

A process normally has one `NetUnit`, which can act as a client and a server at the same time. It uses a single UDP port for all connections.

Most types are in the namespace `Netsphere`. Keys and tokens are in `Netsphere.Crypto`, responders in `Netsphere.Core`, datagram packets in `Netsphere.Packet`, and relays in `Netsphere.Relay`.

## Services

### Method forms

A service is an interface that is marked with `[NetService]` and inherits `INetService`. Each method has one of these forms:

| Form | Purpose | When the call fails |
| --- | --- | --- |
| `Task<NetResultAndValue<T>> M(...)` | Result and value (**recommended**) | `Result` tells the reason |
| `Task<NetResult> M(...)` | Result only | Returns the reason |
| `Task<T?> M(...)` | Value only | Returns `default` |
| `Task M(...)` | No value | Not reported |
| `Task<ReceiveStream?> M(...)` | The server sends a [stream](#streams) | Returns `null` |
| `Task<SendStream?> M(..., long maxLength)` | The client sends a stream | Returns `null` |
| `Task<SendStreamAndReceive<T>?> M(..., long maxLength)` | The client sends a stream and receives a response | Returns `null` |
| `void M(..., ref ResponseChannel<T> channel)` | The client receives the response in a [callback](#responsechannel) | The callback receives the reason |

- The generated proxies do not throw exceptions for network failures.
- Arguments and results must be serializable by Tinyhand. Primitive types, strings, arrays, collections, and `NetNode` work without preparation. Mark your own types with `[TinyhandObject]`.
- Declare arguments and results as nullable if they can be `null`. A `null` for a non-nullable argument is rejected with `DeserializationFailed`.
- `new(NetResult.NotFound)` returns a result without a value. The value on the client is then `null` or `default`.
- A `CancellationToken` can be the last parameter of a method that returns a task, except for uploads, whose last parameter is `long`.
- `ref`, `in`, `out`, and generic methods or interfaces are not supported.

```csharp
[TinyhandObject]
public partial class Person
{
    [Key(0)]
    public string Name { get; set; } = string.Empty;

    [Key(1)]
    public int Age { get; set; }
}

[NetService]
public interface IPersonService : INetService
{
    Task<NetResult> Add(Person person, CancellationToken cancellationToken = default);

    Task<NetResultAndValue<Person?>> Find(string name);
}
```

### Implementation

Mark the implementation with `[NetObject]`. The class must be public or internal, and an assembly can contain only one implementation of each service.

```csharp
[NetObject]
public class PersonService : IPersonService, INetObject
{
    private readonly PersonStore store;

    public PersonService(PersonStore store)
    {// Registered with: new NetUnit.Builder().Configure(context => context.Services.AddSingleton<PersonStore>())
        this.store = store;
    }

    public async Task<NetResult> Add(Person person, CancellationToken cancellationToken)
        => this.store.People.TryAdd(person.Name, person) ? NetResult.Success : NetResult.InvalidOperation;

    public async Task<NetResultAndValue<Person?>> Find(string name)
        => this.store.People.TryGetValue(name, out var person) ? new(person) : new(NetResult.NotFound);

    public void OnConnectionClosed()
    {// Optional (INetObject): release the resources of this connection.
    }
}

public class PersonStore
{
    public ConcurrentDictionary<string, Person> People { get; } = new();
}
```

- **Registration** is automatic for `[NetObject]` classes in loaded assemblies. If the class is in an assembly that is not used before `Build()`, or if you want to supply a factory, register it with `new NetUnit.Builder().ConfigureNetsphere(context => context.AddNetService<IPersonService, PersonService>())`.
- **Enabling** is always explicit. `netUnit.Services.EnableNetService<T>()` applies to connections that are established afterwards, so call it before `Run`. `ServerConnection.GetContext().EnableNetService<T>()` applies to a single connection, for example after authentication.
- **Lifetime**: one object is created for each connection at its first call. Use it for the state of the connection, and inject singletons for shared state. Do not implement `IDisposable`, because the service provider would keep each object until the application ends; use `INetObject`.
- **Threads**: methods run on the thread pool, and calls on the same connection can overlap.
- **Exceptions** are reported to the client as `UnknownError`, but they are not logged. Catch and log them in the method or in a [filter](#filters).
- `TransmissionContext.Current` provides the connection of the request. Methods with a stream set its `Result` to report a failure.

### Filters

A filter runs code before and after service methods. Apply it to an implementation class or to one of its methods.

```csharp
public class LogFilter : IServiceFilter
{
    public async Task Invoke(TransmissionContext context, Func<TransmissionContext, Task> invoker)
    {
        try
        {
            await invoker(context); // Calls the next filter or the method.
        }
        catch (Exception ex)
        {
            Console.WriteLine(ex);
            throw;
        }
    }
}

public class AuthorizeFilter : IServiceFilter
{
    public Task Invoke(TransmissionContext context, Func<TransmissionContext, Task> invoker)
    {
        if (context.IsAuthenticated)
        {
            return invoker(context);
        }

        context.Result = NetResult.NotAuthenticated; // Rejects the call.
        return Task.CompletedTask;
    }
}

[NetObject]
[NetServiceFilter<LogFilter>(Order = 0)]
public class AdministratorService : IAdministratorService
{
    [NetServiceFilter<AuthorizeFilter>(Order = 1)]
    public async Task<NetResult> Restart()
        => NetResult.Success;
}
```

Filters run in ascending `Order`, also for streams and `ResponseChannel` methods. A filter that does not call `invoker` must set `context.Result`. `Arguments` are passed to `SetArguments` before each call. A filter with a parameterless constructor is created for each call; any other filter is taken from the service provider, where you must register it. A shared instance must support concurrent calls.

### ResponseChannel

This form delivers the response to a callback instead of a task, which saves allocations. The server method is synchronous, and calls `SetResponse` with a value that is not `null` before it returns.

```csharp
[NetService]
public interface ICallbackService : INetService
{
    void Sum(int x, int y, ref ResponseChannel<int> channel);
}

[NetObject]
public class CallbackService : ICallbackService
{
    public void Sum(int x, int y, ref ResponseChannel<int> channel)
        => channel.SetResponse(x + y);
}
```

```csharp
var completion = new TaskCompletionSource<NetResultAndValue<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
var channel = new ResponseChannel<int>((result, value) => completion.TrySetResult(new(result, value)));
connection.GetService<ICallbackService>().Sum(1, 2, ref channel);
var response = await completion.Task; // Optional: waits for the callback.
```

The callback is called once, also after a failure. It can run on the receive thread, so it must be short and must not block. `connection.WaitForReceiveCompletion()` waits until all responses have arrived, but not until the callbacks have returned.

## Streams

Streams are disabled by default. Allow them on the server by setting the maximum length before `Run`:

```csharp
netUnit.NetBase.DefaultAgreement.MaxStreamLength = 100_000_000; // Bytes. -1 removes the limit.
```

```csharp
[NetService]
public interface IFileService : INetService
{
    Task<ReceiveStream?> Download(string name);

    Task<SendStream?> Upload(string name, long maxLength);

    Task<SendStreamAndReceive<long>?> UploadAndSum(long maxLength);
}
```

On the server, get the stream from the `TransmissionContext`. The method itself always returns `null`.

```csharp
[NetObject]
public class FileService : IFileService
{
    public async Task<ReceiveStream?> Download(string name)
    {
        var context = TransmissionContext.Current;
        var path = GetPath(name);
        if (!File.Exists(path))
        {
            context.Result = NetResult.NotFound; // The client receives null.
            return null;
        }

        using var file = File.OpenRead(path);
        (context.Result, var stream) = context.GetSendStream(file.Length);
        if (stream is not null)
        {
            await NetHelper.StreamToSendStream(file, stream); // Sends the file and completes the stream.
        }

        return null;
    }

    public async Task<SendStream?> Upload(string name, long maxLength)
    {
        var context = TransmissionContext.Current;
        using var file = File.Create(GetPath(name));
        context.Result = await NetHelper.ReceiveStreamToStream(context.GetReceiveStream(), file);
        return null; // The client receives the result from Complete().
    }

    public async Task<SendStreamAndReceive<long>?> UploadAndSum(long maxLength)
    {
        var stream = TransmissionContext.Current.GetReceiveStream<long>();
        var buffer = new byte[65536];
        var sum = 0L;
        while (true)
        {
            var (result, written) = await stream.Receive(buffer);
            foreach (var x in buffer.AsSpan(0, written))
            {// The last bytes arrive together with Completed.
                sum += x;
            }

            if (result == NetResult.Completed)
            {
                stream.SendAndDispose(sum); // Sends the response.
                return null;
            }
            else if (result != NetResult.Success)
            {// The client canceled the stream, or the connection was closed.
                return null;
            }
        }
    }

    private static string GetPath(string name)
        => Path.Combine(AppContext.BaseDirectory, Path.GetFileName(name) + ".data");
}
```

On the client:

```csharp
var service = connection.GetService<IFileService>();

// Upload a file.
using (var source = File.OpenRead("source.txt"))
{
    var upload = await service.Upload("test", source.Length);
    if (upload is not null)
    {
        var result = await NetHelper.StreamToSendStream(source, upload);
        Console.WriteLine($"Upload: {result}");
    }
}

// Download it.
var download = await service.Download("test");
if (download is not null)
{
    using var destination = File.Create("destination.txt");
    var result = await NetHelper.ReceiveStreamToStream(download, destination);
    Console.WriteLine($"Download: {result}");
}

// Send chunks and receive a response.
var stream = await service.UploadAndSum(maxLength: 6);
if (stream is not null)
{
    if (await stream.Send(new byte[] { 1, 2, 3 }) == NetResult.Success &&
        await stream.Send(new byte[] { 4, 5, 6 }) == NetResult.Success)
    {
        var response = await stream.CompleteSendAndReceive();
        Console.WriteLine($"Sum: {response.Value}"); // 21
    }
}
```

- `maxLength` is the maximum number of bytes and must not be negative. The actual stream can be shorter. The arguments of an upload count toward `MaxStreamLength`.
- Finish a sent stream with `Complete` or `CompleteSendAndReceive`, or discard it with `Cancel`. After a failed or canceled `Send`, the stream has ended, and the peer receives `Canceled`.
- If the service method ends before the stream, `Complete` returns its result, and a further `Send` returns `Canceled`.
- Read a received stream until the result is `Completed`. `Receive` fills the whole buffer unless the stream ends. Any other result than `Success` means that the data is incomplete.
- Await each `Send` and `Receive` before the next one. To abandon a received stream, cancel a `Receive`.
- Do not pause sending for longer than 5 seconds (or `TransmissionTimeout` plus 1 second, if longer). A reader can pause for up to 60 seconds.
- `NetHelper.StreamToSendStream` and `NetHelper.ReceiveStreamToStream` copy from and to any `Stream`. They return `Canceled` after a cancellation, and rethrow exceptions of the `Stream`.

## Connections

### Lifetime

`terminal.Connect(node)` returns `null` if the node does not answer within about 2 seconds, does not accept connections, or has another key.

| `Connection.ConnectMode` | Behavior |
| --- | --- |
| `ReuseIfAvailable` (default) | Returns an open or recently closed connection to the same node, or creates one |
| `ReuseOnly` | Returns an existing connection or `null` |
| `NoReuse` | Always creates a connection |

- Dispose the connection **once for each successful `Connect`**, even if several calls returned the same instance. It is closed with the last reference. `Close()` does the same as `Dispose()`.
- An idle connection is closed after 5 seconds (`MinimumConnectionRetentionMics`). `Connect` opens it again, so call `Connect` for each group of operations instead of keeping a connection for a long time.
- `Connect` creates a new connection if the server has not sent anything for `TransmissionTimeout` although requests were sent to it, for example because it was restarted. A connection that you keep is closed later, when the server has certainly released it.
- A closed connection returns `Closed` for every operation, and `connection.CancellationToken` is canceled. Only a stream that the client was receiving can still be read: `Receive` returns the data that had arrived before the close, and then `Completed`, or `Closed` if the stream is incomplete.
- A connection executes up to 4 requests and streams at the same time (`MaxTransmissions`). Further requests wait in the order of their calls, and return `NoTransmission` after `TransmissionTimeout`. Methods that open an upload or have a `ResponseChannel` do not wait: while all transmissions are in use, an upload returns `null`, and the channel receives `NoTransmission`, at once.
- Call `unit.Terminate()` before the application ends. Afterwards `Connect` returns `null`.

### Timeouts and cancellation

A request returns `Timeout` if the server neither acknowledges it nor sends a part of the response for `TransmissionTimeout` (4 seconds). The transfer of a large block may therefore take longer; pass a `CancellationToken` to limit the whole request. The time starts when the request has been delivered, so if a service method needs more time, increase the value on the server before `Run`:

```csharp
netUnit.NetBase.DefaultAgreement.TransmissionTimeout = TimeSpan.FromSeconds(30);
```

A timeout or a canceled `CancellationToken` stops only the wait of the client. The server method continues, and its own token parameter is always `default`. Repeat a request that changes data only if the server can detect duplicates.

### Bidirectional connections

The server can call services of a connected client. The client enables these services for the connection before it asks the server to call back:

```csharp
// Client
connection.PrepareBidirectionalConnection().GetContext().EnableNetService<INotification>();
var result = await connection.GetService<ISubscription>().Subscribe();
```

```csharp
[NetObject]
public class Subscription : ISubscription
{// Server
    public async Task<NetResult> Subscribe()
    {
        var clientConnection = TransmissionContext.Current.ServerConnection.PrepareBidirectionalConnection();
        return await clientConnection.GetService<INotification>().Notify("Hello");
    }
}

[NetObject]
public class Notification : INotification
{// Client
    public async Task<NetResult> Notify(string message)
    {
        Console.WriteLine(message);
        return NetResult.Success;
    }
}
```

`netUnit.Services` does not apply to the client side of a connection. Do not dispose the connection returned by `ServerConnection.PrepareBidirectionalConnection()` unless you want to close the whole connection. The interface `INetServiceWithConnectBidirectionally` declares a method with which a server can approve bidirectional connections.

## Blocks and responders

A responder handles serialized blocks without a service. It is identified by the types of the request and the response.

```csharp
using Netsphere.Core;

public class LengthResponder : SyncResponder<string, int>
{
    public override NetResultAndValue<int> RespondSync(string value)
        => new(value.Length);
}
```

```csharp
netUnit.Responders.Register(new LengthResponder()); // Server
```

```csharp
var response = await connection.SendAndReceive<string, int>("Netsphere"); // Client: response.Value is 9.
```

A `SyncResponder` runs on the receive thread and must return at once. An `AsyncResponder` runs on the thread pool. Responders are enabled for all connections, and one instance handles concurrent requests. A request without a matching responder returns `Timeout`.

## Options and limits

### NetOptions

| Option | Default | Description |
| --- | --- | --- |
| `Port` | 0 | UDP port, 1024 to 60999. Zero selects an available port. Servers need a fixed port, which must be open in the firewall. |
| `EnableServer` | `false` | Accepts connections |
| `EnablePing` | `true` | Answers pings from public addresses |
| `NodeName` | Random | Name reported to nodes that ping this node |
| `NodeSecretKey` | New key | Secret key of the node as text; see [Identity and security](#identity-and-security) |
| `NodeList` | Empty | Known nodes for `NodeControl`, separated by commas. Their public keys take precedence over the keys in the stored state |
| `NetsphereId` | 0 | Application-defined network number, reported to nodes that ping this node |
| `EnableAlternative` | `false` | Starts a second terminal on UDP port 49151, so that a process can connect to itself (`Alternative.NetNode`). Only one process on a computer can use it. For tests |
| `EnableTemporaryIpv6Address` | `false` | Allows temporary IPv6 addresses (Windows) |

### ConnectionAgreement

The server sends its `NetBase.DefaultAgreement` to each client, so it determines the limits of both sides. Change it before `Run`.

| Limit | Default | Description |
| --- | --- | --- |
| `MaxTransmissions` | 4 | Concurrent requests and streams per connection |
| `MaxBlockSize` | 4 MiB | Maximum size of the serialized arguments or result |
| `MaxStreamLength` | 0 | Maximum length of a stream in bytes; `-1` removes the limit |
| `StreamBufferSize` | 8 MiB | Data of a stream that can be in transit; a larger value helps on fast networks with a long delay |
| `TransmissionTimeout` | 4 seconds | Maximum wait for an acknowledgment or a response; must be positive, up to 24 days |
| `MinimumConnectionRetentionMics` | 5 seconds | Time after which an idle connection is closed, in microseconds; the server waits 2 seconds longer |
| `EnableBidirectionalConnection` | `false` | Set when `ConnectBidirectionally` succeeded |

To raise the limits of a single connection, add `INetServiceWithUpdateAgreement` to the service. The client requests the new limits with a signature, and the server decides:

```csharp
[NetObject]
public class LimitService : ILimitService
{// public interface ILimitService : INetService, INetServiceWithUpdateAgreement
    public async Task<NetResult> UpdateAgreement(CertificateToken<ConnectionAgreement> token)
    {
        var isValid = TransmissionContext.Current.ServerConnection.ValidateAndVerifyWithSalt(token) &&
            token.PublicKey.Equals(Keys.AuthorizedPublicKey) &&
            token.Target.MaxStreamLength is >= 0 and <= 1_000_000_000;
        return isValid ? NetResult.Success : NetResult.NotAuthenticated; // Success raises the limits of both sides.
    }
}
```

```csharp
// Client
var agreement = connection.Agreement with { MaxStreamLength = 1_000_000_000 };
var token = CertificateToken<ConnectionAgreement>.CreateAndSign(agreement, signatureKey, connection);
var result = await connection.GetService<ILimitService>().UpdateAgreement(token);
```

## Identity and security

A node is identified by its public key. RPC, blocks, and streams are encrypted and authenticated with keys that are derived for each connection. A client can only connect to a node whose public key it knows, so distribute the text form of the `NetNode` through a trusted channel.

| Item | Text form | Code |
| --- | --- | --- |
| Address | `192.0.2.1:1981`, `[2001:db8::1]:1981`, or both: `192.0.2.1:1981[2001:db8::1]:1981` | `NetAddress.TryParse`, `ToString` |
| Node | `192.0.2.1:1981(e!...)` | `NetNode.TryParse`, `ToString` |
| Public key | `(e!...)` for nodes, `(s!...)` for signatures. `:` is accepted instead of `!`. | `EncryptionPublicKey.TryParse`, `SignaturePublicKey.TryParse` |
| Secret key | `!!!...!!!(e!...)` | `SeedKey.TryParse`, `UnsafeToString` |

Packets are authenticated, but the transport does not detect a datagram that is repeated or sent back to its sender. Someone who can read the datagrams and send from the address of the peer can use this, for example a node on the path or a relay:

- A request can be executed again, with the identity that the client has set, once the server has forgotten its id. The server remembers it while the client may resend the request, and afterwards until 4,096 further requests of the connection have ended. Methods that change data should be idempotent or carry their own nonce.
- On a [bidirectional connection](#bidirectional-connections), a node can receive its own request as a request of the peer. Do not enable a service for the calls of the peer that the node itself calls on that connection, for example with `connection.PrepareBidirectionalConnection().GetContext()`.

### Permanent node key

```csharp
var nodeKey = SeedKey.NewEncryption();
var secretText = nodeKey.UnsafeToString(); // Keep it in a protected configuration.
var publicText = nodeKey.GetEncryptionPublicKey().ToString(); // Distribute it.
```

Set `NetOptions.NodeSecretKey` to the secret text. It is erased from the options after it was read. If the text is not valid, an error is logged and the node uses a new key.

### Authentication

Encryption does not authorize a client. The client proves its identity with a signature, and the service checks the public key:

```csharp
// Client: signatureKey was created with SeedKey.NewSignature().
var token = AuthenticationToken.CreateAndSign(signatureKey, connection);
var result = await connection.SetAuthenticationToken(token);
```

```csharp
// Server: in a service method or filter
if (!TransmissionContext.Current.AuthenticationTokenEquals(Keys.AuthorizedPublicKey))
{
    return NetResult.NotAuthenticated;
}
```

- A token is valid only for one direction of the connection for which it was signed. Call `SetAuthenticationToken` again for a new connection.
- On a [bidirectional connection](#bidirectional-connections), the server authenticates in the same way with the connection returned by `PrepareBidirectionalConnection()`. The server cannot present the token of the client as its own, and the client cannot present the token of the server.
- A connection keeps its first identity. Another key returns `InvalidOperation`.
- `CertificateToken<T>` combines any serializable data with a signature. Verify it with `connection.ValidateAndVerifyWithSalt(token)`, and compare `token.PublicKey` with the authorized key.
- `connection.EmbryoSalt` is the same in both directions. If you bind a signature to it by hand (`seedKey.SignWithSalt(token, connection.EmbryoSalt)`, `token.ValidateAndVerify(connection.EmbryoSalt)`), the peer can present the token as its own, and on the opposite side of a bidirectional connection it does not match the methods above.

### Unsafe connections

`UnsafeConnect(address)` requests the public key from the address itself. It cannot detect an attacker who answers in place of the node, so use it only for development. Both nodes must call `Run` with `allowUnsafeConnection: true`.

```csharp
// using (var connection = await netUnit.NetTerminal.UnsafeConnect(new(IPAddress.Loopback, 1981)))
```

## Relays

A relay forwards encrypted packets for another node. The node builds a circuit of relays:

- `terminal.OutgoingCircuit` (up to 5 relays) hides the address of the node from the servers to which it connects.
- `terminal.IncomingCircuit` (1 relay) gives the node an address at the relay, through which other nodes can connect to it.

By default a node does not act as a relay. This server provides relays to the owner of a signature key:

```csharp
var unit = new NetUnit.Builder()
    .Configure(context => context.Services.AddSingleton<IRelayControl, CertificateRelayControl>())
    .Build();
var relayControl = (CertificateRelayControl)unit.Context.ServiceProvider.GetRequiredService<IRelayControl>();
relayControl.SetCertificatePublicKey(relayPublicKey);
await unit.Run(new NetOptions { Port = 1982, EnableServer = true }, allowUnsafeConnection: false);
```

Another node adds the relay to its circuit:

```csharp
static async Task<RelayResult> AddRelay(NetTerminal terminal, NetNode relayNode, SeedKey relayKey, bool incoming)
{
    var circuit = incoming ? terminal.IncomingCircuit : terminal.OutgoingCircuit;
    using var connection = await terminal.ConnectForRelay(relayNode, incoming, circuit.NumberOfRelays);
    if (connection is null)
    {
        return RelayResult.ConnectionFailure;
    }

    var block = circuit.NewAssignRelayBlock();
    var token = CertificateToken<AssignRelayBlock>.CreateAndSign(block, relayKey, connection);
    var response = await connection.SendAndReceive<CertificateToken<AssignRelayBlock>, AssignRelayResponse>(token);
    return response.IsSuccessAndValid
        ? await circuit.AddRelay(block, response.Value, connection)
        : RelayResult.ConnectionFailure;
}
```

```csharp
// Outgoing: connect through at least one relay.
var connection = await terminal.Connect(node, minimumNumberOfRelays: 1);
```

```csharp
// Incoming: publish this node instead of the own address.
terminal.IncomingCircuit.AllowUnknownIncoming = true; // Before AddRelay: accept nodes to which this node has not connected.
var result = await AddRelay(terminal, relayNode, relayKey, incoming: true);
if (terminal.IncomingCircuit.TryGetOutermostAddress(out var address))
{
    var publicNode = new NetNode(address, terminal.NodePublicKey);
}
```

A `CertificateRelayControl` provides up to 100 relays. Each relay ends after 100,000 forwarded packets or 5 minutes without use; the library keeps an incoming circuit in use. If a relay is lost, the whole circuit and its connections are closed. Adding a relay to a circuit that already has relays also closes the connections that use the circuit, so build the whole circuit before you connect. Implement `IRelayControl` for other rules.

## Utilities

| Type | Purpose |
| --- | --- |
| `terminal.PacketTerminal` | Exchanges single unencrypted datagrams. `SendAndReceive<PingPacket, PingPacketResponse>(address, new())` returns the round-trip time and the endpoint of this node as seen by the other node. |
| `NetStats` | Reported public addresses and the reachability of this node |
| `NetStatsHelper` | Asks external web services for the public address of this computer |
| `NodeControl` | Lists of known nodes that the application maintains, starting with `NetOptions.NodeList` |
| `Mics`, `Time`, `MicsRange` | Time in microseconds as `long`. `Mics.FastUtcNow` and similar properties are cached and cost almost nothing; the running terminal updates them. `Mics.GetUtcNow()` reads the clock. |
| `NtpCorrection` | Corrects `Mics.GetCorrected()` with NTP servers. Call `CorrectMicsAndUnitLogger()`, or let `NtpMachine` do it every hour. |
| `ClockHand` | Notifies `IClockHandTarget` listeners of each second and minute after `SendSignal(ExecutionSignal.Start)`. It is not a precise timer. |
| `IdFileLogger<TOption>` | Log output that writes one file for each event id |

The library logs through [Arc.Unit](https://github.com/archi-Doc/Arc.Unit), which writes all messages to the console by default. To suppress debug messages:

```csharp
using Arc.Unit;

var builder = new NetUnit.Builder()
    .Configure(context => context.AddLogOutputResolver(x =>
    {
        if (x.LogLevel == LogLevel.Debug)
        {
            x.SetOutput<EmptyLogOutput>();
        }
        else
        {
            x.SetOutput<ConsoleLogOutput>();
        }
    }));
```

## Cautions

### Memory ownership

A single argument or a result of type `byte[]`, `Memory<byte>`, `ReadOnlyMemory<byte>`, `BytePool.RentedMemory`, or `BytePool.RentedReadOnlyMemory` is transferred without serialization. In this format `null` arrives as an empty array; use `NetResultAndValue<byte[]?>` to distinguish them.

| Memory | Rule |
| --- | --- |
| `Memory<byte>` or rented memory as an argument in the service method | Valid only until the method returns. Copy the data to keep it. You can return the argument or a slice of it as the result, without `IncrementAndShare()`. |
| Other rented memory as a result in the service method | The library returns it to the pool after sending. Do not use it afterwards. |
| Rented memory as a result on the client | The client must call `Return()` once. |
| `byte[]` or `Memory<byte>` as a result on the client | An independent copy |
| Buffer passed to `Send` or `Receive` of a stream | Do not modify or reuse it until the task has completed. |

Copying a `RentedMemory` does not create another reference. Call `IncrementAndShare()` for each additional owner, and `Return()` once for each reference.

### Concurrency

- A connection, its services, and its proxies support concurrent calls. The order of concurrent requests is not guaranteed.
- Service objects, shared filters, and responders are called concurrently, so protect their state.
- A stream and a `TransmissionContext` are not intended for concurrent use.

### Compatibility

- The ids of services and methods are derived from the full names of the interface, the method, and the parameter types. If you change one of these, old clients receive `NoNetService`. You can add methods without affecting old clients.
- A changed return type is not detected. Add a new method instead.
- `[NetService(id)]` sets the service id, for example to resolve a conflict reported by the generator.
- Build both sides with the same version of Netsphere.
- A token that is signed or verified with the connection returned by `PrepareBidirectionalConnection()` is not accepted between a node of version 0.65.0 or earlier and a newer node.

## Results

`result.IsSuccess` is `true` for `Success` and `Completed`.

| `NetResult` | Meaning |
| --- | --- |
| `Success` | The operation succeeded |
| `Completed` | The end of a stream was reached; data returned with it is valid |
| `UnknownError` | The service method threw an exception |
| `Timeout` | No response in time, or no [responder](#blocks-and-responders); the server may have executed the request |
| `Canceled` | Canceled by the token or by the peer |
| `Closed` | The connection or terminal is closed; connect again. If it was closed while the request was in progress, the server may have executed the request |
| `InvalidData` | Invalid data, for example a token whose signature is wrong |
| `InvalidOperation` | Not allowed in the current state |
| `InvalidEndpoint` | The address has no usable endpoint |
| `InvalidRelay` | The circuit does not have the required relays |
| `SerializationFailed`, `DeserializationFailed` | The types do not match, or `null` was sent for a non-nullable argument |
| `BlockSizeLimit` | Larger than `MaxBlockSize` |
| `StreamLengthLimit` | Longer than `MaxStreamLength` or the declared length |
| `NoNetwork` | No network for the required address family |
| `NoNetService` | The service is not enabled for the connection, or the method does not exist |
| `NoTransmission` | All transmissions of the connection stayed in use |
| `NotAuthenticated` | The client is not authenticated |
| `NotFound`, `Refused` | Not used by the library; available for services |
| `NotReceived` | Used only inside the library |

Service methods can return any of these values.

## Troubleshooting

| Problem | Check |
| --- | --- |
| `Connect` returns `null` | Address and public key, `EnableServer`, a fixed `Port`, firewall and NAT (UDP), and whether `Run` has completed |
| `NoNetService`, or `default` from `Task<T>` | Whether the service was enabled before the client connected, and whether both sides use the same interface |
| `StreamLengthLimit`, or `null` instead of a stream | `DefaultAgreement.MaxStreamLength` of the **server**, which is 0 by default. For an upload also whether `MaxTransmissions` requests are running on the connection |
| `Timeout` after 4 seconds | `DefaultAgreement.TransmissionTimeout` of the server |
| `GetService` throws `InvalidOperationException` | Whether the interface has `[NetService]` and inherits `INetService`, and the messages of the source generator (`NSG...`) in the build output |
| `EnableNetService` throws `InvalidOperationException` | Whether the implementation has `[NetObject]`, and its assembly was loaded before `Build()` |
| The source generator does not run | Whether the project references the package `Netsphere` directly. Add the package `Tinyhand` if `[TinyhandObject]` types are not generated. |
| The state of a service is lost | The state of an object belongs to a connection; use an injected singleton |
| The process cannot connect to itself | `EnableAlternative`, or a second `NetUnit` with another port |

## Repository

```shell
dotnet build Netsphere.slnx -c Release
dotnet test --project xUnitTest/xUnitTest.csproj -c Release
```

| Folder | Content |
| --- | --- |
| [Netsphere](https://github.com/archi-Doc/Netsphere/tree/main/Netsphere) | The library |
| [NetsphereGenerator](https://github.com/archi-Doc/Netsphere/tree/main/NetsphereGenerator) | The source generator, which is part of the package. A project that references the library as a project must also reference the generator as an analyzer; see [QuickStartServer.csproj](https://github.com/archi-Doc/Netsphere/blob/main/QuickStartServer/QuickStartServer.csproj). |
| [QuickStartServer](https://github.com/archi-Doc/Netsphere/tree/main/QuickStartServer), [QuickStartClient](https://github.com/archi-Doc/Netsphere/tree/main/QuickStartClient) | Small examples |
| [Netsphere.Runner](https://github.com/archi-Doc/Netsphere/tree/main/Netsphere.Runner), [Netsphere.DataServer](https://github.com/archi-Doc/Netsphere/tree/main/Netsphere.DataServer) | Applications: remote restart of containers, and a file server |
| [xUnitTest](https://github.com/archi-Doc/Netsphere/tree/main/xUnitTest) | Tests, which also show the use of [filters](https://github.com/archi-Doc/Netsphere/blob/main/xUnitTest/Services/IFilterTestService.cs), [streams](https://github.com/archi-Doc/Netsphere/blob/main/xUnitTest/Services/IStreamService.cs), and [relays](https://github.com/archi-Doc/Netsphere/blob/main/xUnitTest/Tests/RelayTest.cs) |
| [tools/CoreBenchmarks](https://github.com/archi-Doc/Netsphere/tree/main/tools/CoreBenchmarks) | Microbenchmarks |
| [tools/LinkBenchmarks](https://github.com/archi-Doc/Netsphere/tree/main/tools/LinkBenchmarks) | Measures how long transfers take over emulated links with a delay, losses, a limited rate, or interruptions |

Collect the test coverage (the second command is for PowerShell):

```shell
dotnet tool restore
dotnet build xUnitTest/xUnitTest.csproj -c Debug -t:Rebuild -p:EmitCompilerGeneratedFiles=true -p:CompilerGeneratedFilesOutputPath=obj/CoverageGenerated
dotnet tool run dotnet-coverage collect -f cobertura -o artifacts/coverage.xml dotnet xUnitTest/bin/Debug/net11.0/xUnitTest.dll
```

```powershell
./tools/Summarize-Coverage.ps1 -Path artifacts/coverage.xml
./tools/Summarize-Coverage.ps1 -Path artifacts/coverage.xml -Module xUnitTest -SourceKind Generated -FilePattern '*gen.Netsphere.*.cs'
```

Run the benchmarks separately from the tests, because both use the diagnostic terminal:

```shell
dotnet run --project tools/CoreBenchmarks/CoreBenchmarks.csproj -c Release -- artifacts/core-benchmark.json
dotnet run --project tools/LinkBenchmarks/LinkBenchmarks.csproj -c Release -- -output artifacts/links.csv
```

The second one runs 79 scenarios in about 10 minutes. `-filter` selects them by a part of the name, `-repeat` runs them several times, and `-baseline` compares the results with the file of an earlier run. `-list true` shows the names, and `-help` all options:

```shell
dotnet run --project tools/LinkBenchmarks/LinkBenchmarks.csproj -c Release -- -filter loss2 -repeat 3 -baseline artifacts/links.csv
```

Netsphere is licensed under the [MIT license](https://github.com/archi-Doc/Netsphere/blob/main/LICENSE).
