// Copyright (c) All contributors. All rights reserved. Licensed under the MIT license.

extern alias GeneratorAssembly;

using System.Collections.Immutable;
using GeneratorAssembly::Netsphere.Generator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Netsphere;
using Xunit;

namespace xUnitTest.NetsphereTest;

/// <summary>
/// Runs the source generator on source code that is not a part of this project: code that does not compile, code that gives a diagnostic, and the code of a user without the global usings of this project.
/// </summary>
public class GeneratorDriverTest
{
    private const string Header = "using System; using System.Threading; using System.Threading.Tasks; using Netsphere;\r\n";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);
    private static readonly CSharpParseOptions ParseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
    private static readonly ImmutableArray<MetadataReference> References = GetReferences();

    [Theory]
    [InlineData("Core.Services")] // The first part is also the name of a namespace of Netsphere.
    [InlineData("Service")]
    [InlineData("Stats.Reports")]
    [InlineData("Logging")]
    [InlineData("Relay")]
    [InlineData("Packet")]
    [InlineData("Internal")]
    [InlineData("Netsphere.Extensions")]
    [InlineData("Application.Netsphere")]
    [InlineData("")]
    public async Task AServiceCanBeDeclaredInAnyNamespace(string name)
    {// The generated code names the types of the user without global::, and it was in a namespace below Netsphere, where Core was taken for Netsphere.Core.
        var source = $$"""
            {{(name.Length == 0 ? string.Empty : $"namespace {name};")}}
            public class Person { }
            public enum Mode { A, B }
            [NetService] public interface IUserService : INetService
            {
                Task<int> Add(int x, Mode mode);
                Task<Person?> Find(Person person, Mode[] modes);
                Task<NetResultAndValue<int>> Get(string text, CancellationToken cancellationToken);
                Task<ReceiveStream?> Download(string name);
                Task<SendStreamAndReceive<int>?> Upload(string name, long length);
                void Notify(int x, ref ResponseChannel<int> channel);
            }

            public sealed class PassFilter : IServiceFilter
            {
                public Task Invoke(TransmissionContext context, Func<TransmissionContext, Task> invoker) => invoker(context);
            }

            [NetObject] [NetServiceFilter<PassFilter>] public class UserService : IUserService
            {
                public Task<int> Add(int x, Mode mode) => Task.FromResult(x);
                public Task<Person?> Find(Person person, Mode[] modes) => Task.FromResult<Person?>(person);
                public Task<NetResultAndValue<int>> Get(string text, CancellationToken cancellationToken) => Task.FromResult(new NetResultAndValue<int>(1));
                public Task<ReceiveStream?> Download(string name) => Task.FromResult<ReceiveStream?>(null);
                public Task<SendStreamAndReceive<int>?> Upload(string name, long length) => Task.FromResult<SendStreamAndReceive<int>?>(null);
                public void Notify(int x, ref ResponseChannel<int> channel) { }
            }
            """;
        var (diagnostics, output) = await Run(source);
        Assert.Empty(diagnostics);
        AssertCompiles(output);
        Assert.Equal(3, output.SyntaxTrees.Count()); // The client side and the server side
    }

    [Theory]
    [InlineData("")]
    [InlineData("namespace Application;")]
    public async Task ATypeCanHaveTheNameOfATypeOfNetsphere(string declaration)
    {// The generated code uses the types of Netsphere without their namespace, and must not find a type of the user first.
        var names = typeof(Connection).Assembly.GetExportedTypes().Concat(typeof(NetResult).Assembly.GetExportedTypes())
            .Where(x => x.Namespace == "Netsphere" && !x.IsNested && !x.IsGenericType && !x.Name.EndsWith("Attribute"))
            .Select(x => x.Name)
            .Except(["INetService", "TransmissionContext"]) // Used below, where the types of the user come first.
            .Distinct();
        var (diagnostics, output) = await Run($$"""
            {{declaration}}
            [NetService] public interface IUserService : INetService { Task<int> Add(int x, int y); }
            [NetObject] public class UserService : IUserService { public Task<int> Add(int x, int y) => Task.FromResult(x + y); }
            {{string.Join(' ', names.Select(x => $"public class {x} {{ }}"))}}
            """);
        Assert.Empty(diagnostics);
        AssertCompiles(output);
        Assert.Equal(3, output.SyntaxTrees.Count());
    }

    [Theory]
    [InlineData("public class UserService : UserService, IUserService { }")] // While the name of another base class is being typed.
    [InlineData("public class UserService : MissingBase, IUserService { }")]
    [InlineData("public class UserService : Second, IUserService { } public class Second : UserService { }")]
    [InlineData("public class UserService : IUserService, UserService { }")]
    public async Task ACircularOrMissingBaseClassEndsTheGenerator(string declaration)
    {// The base class was found by its name, so it was the class itself, and the loop over the base classes did not end: the compiler of an IDE stayed busy.
        var (_, output) = await Run($$"""
            [NetService] public interface IUserService : INetService { }
            [NetObject] {{declaration}}
            """);
        Assert.Contains(output.GetDiagnostics(TestContext.Current.CancellationToken), x => x.Id is "CS0146" or "CS0246" or "CS1722"); // It is left to the compiler to report the error.
    }

    [Fact]
    public async Task ABaseClassOfAnotherAssemblyCanHaveTheSameName()
    {// The base class was found by its full name, so it was the class itself, and the generator did not end.
        var old = Compile("Old", "namespace Application; public class UserService { }");
        var (diagnostics, output) = await Run(
            """
            extern alias Old;
            namespace Application;
            [NetService] public interface IUserService : INetService { Task<int> Add(int x); }
            [NetObject] public class UserService : Old::Application.UserService, IUserService { public Task<int> Add(int x) => Task.FromResult(x); }
            """,
            old.ToMetadataReference(["Old"]));
        Assert.Empty(diagnostics);
        AssertCompiles(output);
        Assert.Equal(3, output.SyntaxTrees.Count());
    }

    [Fact]
    public async Task AnIndirectBaseClassOfAnotherAssemblyCanHaveTheSameName()
    {// The base class of the base class was found by its full name, and the loop over the base classes did not end.
        var old = Compile("Old", "namespace Application; public class UserService { } public class CachedUserService : UserService { }");
        var (diagnostics, output) = await Run(
            """
            namespace Application;
            [NetService] public interface IUserService : INetService { Task<int> Add(int x); }
            [NetObject] public class UserService : CachedUserService, IUserService { public Task<int> Add(int x) => Task.FromResult(x); }
            """,
            old.ToMetadataReference());
        Assert.Empty(diagnostics);
        AssertCompiles(output);
        Assert.Equal(3, output.SyntaxTrees.Count());
    }

    [Theory]
    [InlineData("[Tags(null)]")]
    [InlineData("[Tags(Names = null)]")]
    [InlineData("[Tags]")]
    [InlineData("[Tags(\"a\", \"b\", Names = new[] { \"c\" })]")]
    public async Task AnAttributeCanHaveNullForAnArray(string attribute)
    {// The generator threw an exception, and no service of the project was generated.
        var (diagnostics, output) = await Run($$"""
            [AttributeUsage(AttributeTargets.All)] public sealed class TagsAttribute(params string[]? tags) : Attribute { public string[]? Names { get; set; } }
            {{attribute}} [NetService] public interface IUserService : INetService { {{attribute}} Task Method(); }
            {{attribute}} [NetObject] public class UserService : IUserService { {{attribute}} public Task Method() => Task.CompletedTask; }
            """);
        Assert.Empty(diagnostics);
        AssertCompiles(output);
        Assert.Equal(3, output.SyntaxTrees.Count());
    }

    [Theory]
    [InlineData("#nullable disable")]
    [InlineData("#nullable enable")]
    public async Task TheGeneratedCodeHasNoWarnings(string nullable)
    {// A #pragma of the user does not reach the generated code, so the warnings could not be suppressed.
        var (diagnostics, output) = await Run($$"""
            {{nullable}}
            #pragma warning disable
            [Obsolete] public enum OldMode { A }
            [NetService] public interface IUserService : INetService
            {
                [Obsolete("Use Current.")] Task Previous();
                Task Old(OldMode mode);
                Task<ReceiveStream> Download(string name);
            }

            public sealed class ArgumentFilter : IServiceFilter
            {
                public void SetArguments(object[] args) { }
                public Task Invoke(TransmissionContext context, Func<TransmissionContext, Task> invoker) => invoker(context);
            }

            [NetObject] [NetServiceFilter<ArgumentFilter>(Arguments = new object[] { null, 1L })] public class UserService : IUserService
            {
                public Task Previous() => Task.CompletedTask;
                public Task Old(OldMode mode) => Task.CompletedTask;
                public Task<ReceiveStream> Download(string name) => Task.FromResult<ReceiveStream>(null);
            }
            """);
        Assert.Empty(diagnostics.Where(x => x.Id != "NSG010"));
        AssertCompiles(output);
    }

    [Theory]
    [InlineData("NSG010", "Task<string>", "Task.FromResult(string.Empty)")] // A warning: a response without a value is null.
    [InlineData("NSG008", "int", "0")] // An error: a service method is asynchronous.
    public async Task ADiagnosticOfAnotherProjectHasNoFile(string id, string returnType, string value)
    {// An IDE references the projects of a solution as compilations. A location in one of their files cannot be reported, and the generator threw an exception.
        var shared = Compile("Shared", $$"""
            namespace Shared;
            [NetService] public interface IUserService : INetService { {{returnType}} Get(int id); }
            """);
        Assert.DoesNotContain(shared.GetDiagnostics(TestContext.Current.CancellationToken), x => x.Severity >= DiagnosticSeverity.Warning);
        var (diagnostics, output) = await Run(
            $$"""
            [NetObject] public class UserService : Shared.IUserService { public {{returnType}} Get(int id) => {{value}}; }
            """,
            shared.ToMetadataReference());
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(id, diagnostic.Id);
        Assert.Equal(Location.None, diagnostic.Location);
        AssertCompiles(output);
    }

    [Theory]
    [InlineData("NSG003", "[NetService] public interface IUserService<T> : INetService { }")]
    [InlineData("NSG003", "[NetService] public interface IUserService : INetService { Task Method<T>(T value); }")]
    [InlineData("NSG004", "[NetService] public interface IUserService { }")]
    [InlineData("NSG004", "[NetObject] public class UserService { }")]
    [InlineData("NSG005", "[NetService] public interface IUserService : INetService { } public class Outer { [NetObject] private class UserService : IUserService { } }")]
    [InlineData("NSG006", "[NetService(1)] public interface IFirst : INetService { } [NetService(ServiceId = 1)] public interface ISecond : INetService { }")]
    [InlineData("NSG007", "[NetService] public interface IUserService : INetService { } [NetObject] public class First : IUserService { } [NetObject] public class Second : IUserService { }")]
    [InlineData("NSG008", "[NetService] public interface IUserService : INetService { int Method(); }")]
    [InlineData("NSG008", "[NetService] public interface IUserService : INetService { void Method(); }")]
    [InlineData("NSG010", "[NetService] public interface IUserService : INetService { Task<string> Method(); }")]
    [InlineData("NSG012", "[NetService] public interface IUserService : INetService { } [NetObject] [NetServiceFilter<PassFilter>] [NetServiceFilter<PassFilter>] public class UserService : IUserService { }")]
    [InlineData("NSG013", "[NetService] public interface IUserService : INetService { } [NetObject] [NetServiceFilter<Uri>] public class UserService : IUserService { }")]
    [InlineData("NSG014", "[NetService] public interface IUserService : INetService { Task<SendStream?> Method(); }")]
    [InlineData("NSG014", "[NetService] public interface IUserService : INetService { Task<SendStreamAndReceive<int>?> Method(long length, int x); }")]
    [InlineData("NSG015", "[NetService] public interface IUserService : INetService { void Method(ResponseChannel<int> channel); }")]
    [InlineData("NSG016", "[NetService] public interface IUserService : INetService { Task Method(CancellationToken cancellationToken, int x); }")]
    [InlineData("NSG017", "[NetService] public interface IUserService : INetService { Task Method(ref int x); }")]
    [InlineData("NSG018", "[NetObject] public class UserService : IPlainService { } public interface IPlainService : INetService { }")]
    public async Task AWrongDeclarationIsReported(string id, string source)
    {
        var (diagnostics, output) = await Run(source + " public sealed class PassFilter : IServiceFilter { public Task Invoke(TransmissionContext context, Func<TransmissionContext, Task> invoker) => invoker(context); }");
        Assert.NotEmpty(diagnostics);
        Assert.All(diagnostics, x =>
        {
            Assert.Equal(id, x.Id);
            Assert.Same(output.SyntaxTrees.First(), x.Location.SourceTree); // It is shown at the declaration.
        });

        // Nothing is generated after an error.
        Assert.Equal(diagnostics.Any(x => x.Severity == DiagnosticSeverity.Error), output.SyntaxTrees.Count() == 1);
    }

    private static ImmutableArray<MetadataReference> GetReferences()
    {// The runtime, Netsphere, and the packages that it uses
        var builder = ImmutableArray.CreateBuilder<MetadataReference>();
        foreach (var x in ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator))
        {
            var name = Path.GetFileNameWithoutExtension(x);
            if (name != "xUnitTest" && name != "NetsphereGenerator" && !name.StartsWith("Microsoft.CodeAnalysis"))
            {
                builder.Add(MetadataReference.CreateFromFile(x));
            }
        }

        return builder.ToImmutable();
    }

    private static CSharpCompilation Compile(string name, string source, params MetadataReference[] references)
    {
        var position = source.StartsWith("extern alias") ? source.IndexOf(';') + 1 : 0; // It must come before the using directives.
        var tree = CSharpSyntaxTree.ParseText(source.Insert(position, Header), ParseOptions, name + ".cs", cancellationToken: TestContext.Current.CancellationToken);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable);
        return CSharpCompilation.Create(name, [tree], References.AddRange(references), options);
    }

    private static async Task<(ImmutableArray<Diagnostic> Diagnostics, Compilation Output)> Run(string source, params MetadataReference[] references)
    {
        var compilation = Compile("Application", source, references);
        var run = Task.Run(
            () =>
            {
                var driver = CSharpGeneratorDriver.Create([new NetsphereGenerator().AsSourceGenerator()], parseOptions: ParseOptions)
                    .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics, TestContext.Current.CancellationToken);
                Assert.Null(Assert.Single(driver.GetRunResult().Results).Exception);
                return (diagnostics, output);
            },
            TestContext.Current.CancellationToken);
        return await run.WaitAsync(Limit, TestContext.Current.CancellationToken);
    }

    private static void AssertCompiles(Compilation output)
    {// The code of a test may have warnings, the generated code may not.
        var original = output.SyntaxTrees.First();
        Assert.Empty(output.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(x => x.Severity == DiagnosticSeverity.Error || (x.Severity == DiagnosticSeverity.Warning && x.Location.SourceTree != original)));
    }
}
