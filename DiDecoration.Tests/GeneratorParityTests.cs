using System.Reflection;
using DiDecoration.Extensions;
using DiDecoration.Generators;
using DiDecoration.Utils;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace DiDecoration.Tests;

/// <summary>
/// The runtime scan and the source generator implement the same rules twice. These tests compile one set of classes,
/// register it through both, and compare the resulting containers.
/// </summary>
public sealed class GeneratorParityTests
{
    private static readonly Assembly Fixture = CompileFixture();

    [Fact]
    public void Service_registrations_are_identical_and_in_the_same_order()
    {
        var runtime = DescribeServices(RegisterAtRuntime());
        var generated = DescribeServices(RegisterGenerated());

        Assert.NotEmpty(runtime);
        Assert.Equal(runtime, generated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Keyed_services_resolve_by_key_only(bool generated)
    {
        using var provider = Build(generated);

        Assert.Equal("UtcClock", provider.GetRequiredKeyedService(Type("IClock"), "utc").GetType().Name);
        Assert.Equal("EnumClock", provider.GetRequiredKeyedService(Type("IClock"), Enum.Parse(Type("Zone"), "Local")).GetType().Name);
        Assert.Equal("LongClock", provider.GetRequiredKeyedService(Type("IClock"), -1L).GetType().Name);
        Assert.Equal("TypeClock", provider.GetRequiredKeyedService(Type("IClock"), typeof(string)).GetType().Name);
        Assert.Null(provider.GetService(Type("IClock")));
        Assert.Null(provider.GetService(Type("UtcClock")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void First_registration_wins_by_type_name(bool generated)
    {
        using var provider = Build(generated);

        Assert.Equal("ConsoleSender", provider.GetRequiredService(Type("ISender")).GetType().Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Base_class_can_be_the_service_type(bool generated)
    {
        using var provider = Build(generated);

        Assert.Equal("EmailHandler", provider.GetRequiredService(Type("HandlerBase")).GetType().Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Hosted_services_are_registered_once_and_share_the_declared_instance(bool generated)
    {
        using var provider = Build(generated);
        var hosted = provider.GetServices<IHostedService>().ToArray();

        Assert.Equal(["KeyedWorker", "LinkedWorker", "PartialWorker"], hosted.Select(service => service.GetType().Name));
        Assert.Same(provider.GetRequiredKeyedService(Type("IKeyedWorker"), "worker"), hosted[0]);
        Assert.Same(provider.GetRequiredService(Type("ILinkedWorker")), hosted[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Http_clients_get_their_settings_and_run_handlers_that_are_not_registered(bool generated)
    {
        using var provider = Build(generated);
        var client = provider.GetRequiredService(Type("CatalogClient"));
        var http = (HttpClient)Type("CatalogClient").GetProperty("Http")!.GetValue(client)!;

        Assert.Equal(new Uri("https://api.example.com/"), http.BaseAddress);
        Assert.Equal(TimeSpan.FromSeconds(12), http.Timeout);
        Assert.Equal("1", http.DefaultRequestHeaders.GetValues("X-Test").Single());
        using var response = await http.GetAsync("/");
        Assert.Equal("StubHandler", response.ReasonPhrase);

        var named = provider.GetRequiredService<IHttpClientFactory>().CreateClient(Type("CatalogClient").FullName!);
        Assert.Equal(http.BaseAddress, named.BaseAddress);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Record_options_are_bound(bool generated)
    {
        using var provider = Build(generated);
        var options = provider.GetRequiredService(typeof(IOptions<>).MakeGenericType(Type("RecordOptions")));
        var value = options.GetType().GetProperty("Value")!.GetValue(options)!;

        Assert.Equal("bound", value.GetType().GetProperty("Label")!.GetValue(value));
    }

    [Fact]
    public void Analyze_reports_no_issues_for_the_fixture()
        => Assert.Empty(DecorationDiagnostics.Analyze(Fixture));

    private static Type Type(string name) => Fixture.GetType($"Parity.{name}", throwOnError: true)!;

    private static ServiceProvider Build(bool generated)
        => (generated ? RegisterGenerated() : RegisterAtRuntime()).BuildServiceProvider();

    private static IConfiguration Configuration()
        => new ConfigurationBuilder().AddInMemoryCollection([new("Record:Label", "bound")]).Build();

    private static IServiceCollection RegisterAtRuntime()
        => new ServiceCollection().RegisterDecorators(Configuration(), Fixture);

    private static IServiceCollection RegisterGenerated()
        => (IServiceCollection)Fixture.GetType("DiDecoration.Generated.DecorationRegistrationExtensions", throwOnError: true)!
            .GetMethod("RegisterDecoratorsGenerated")!
            .Invoke(null, [new ServiceCollection(), Configuration()])!;

    private static string[] DescribeServices(IServiceCollection services)
        => services
            .Select(descriptor => (
                Descriptor: descriptor,
                Implementation: descriptor.IsKeyedService ? descriptor.KeyedImplementationType : descriptor.ImplementationType))
            .Where(item => item.Implementation?.Assembly == Fixture)
            .Select(item => $"{item.Descriptor.Lifetime} {item.Descriptor.ServiceType} [{item.Descriptor.ServiceKey?.GetType().Name}:{item.Descriptor.ServiceKey}] -> {item.Implementation}")
            .ToArray();

    private static Assembly CompileFixture()
    {
        var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
        var compilation = CSharpCompilation.Create(
            $"Parity_{Guid.NewGuid():N}",
            [CSharpSyntaxTree.ParseText(Source, parseOptions)],
            Stage4GeneratorTests.GetMetadataReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        CSharpGeneratorDriver.Create(new DecorationRegistrationGenerator())
            .WithUpdatedParseOptions(parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

        using var stream = new MemoryStream();
        var result = output.Emit(stream);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return Assembly.Load(stream.ToArray());
    }

    private const string Source = """
using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using DiDecoration.Attributes;
using Microsoft.Extensions.Hosting;

namespace Parity
{
    public enum Zone { Utc, Local }
    public interface IClock { }
    [SingletonService("utc", typeof(IClock))] public class UtcClock : IClock { }
    [ScopedService(Zone.Local, typeof(IClock))] public class EnumClock : IClock { }
    [SingletonService(-1L, typeof(IClock))] public class LongClock : IClock { }
    [SingletonService(typeof(string), ServiceTypes = new[] { typeof(IClock) }, Key = typeof(string))] public class TypeClock : IClock { }

    // Declared in reverse name order on purpose.
    public interface ISender { }
    [SingletonService(typeof(ISender))] public class SmtpSender : ISender { }
    [SingletonService(typeof(ISender))] public class ConsoleSender : ISender { }

    public interface IPlugin { }
    [TransientService(typeof(IPlugin), Multiple = true)] public class PluginB : IPlugin { }
    [TransientService(typeof(IPlugin), Multiple = true)] public class PluginA : IPlugin { }

    public interface IReader { }
    public interface IWriter { }
    [SingletonService(typeof(IWriter), typeof(IReader))] public class Store : IReader, IWriter { }

    public abstract class HandlerBase { }
    [SingletonService(typeof(HandlerBase))] public class EmailHandler : HandlerBase { }

    public interface IRepository<T> { }
    [ScopedService(typeof(IRepository<>))] public class Repository<T> : IRepository<T> { }
    [ScopedService] public class RepositoryCache { }

    public class Outer { [ScopedService] public class Nested { } }
    [ScopedService] public class OuterZ { }

    [SingletonService] public record RecordService;
    [SingletonService] public abstract class AbstractService { }

    public abstract class WorkerBase : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [BackgroundService] public partial class PartialWorker : WorkerBase { }
    [Serializable] public partial class PartialWorker { }

    public interface ILinkedWorker { }
    [SingletonService(typeof(ILinkedWorker))]
    [BackgroundService(typeof(ILinkedWorker))]
    public class LinkedWorker : WorkerBase, ILinkedWorker { }

    public interface IKeyedWorker { }
    [SingletonService("worker", typeof(IKeyedWorker))]
    [BackgroundService(typeof(IKeyedWorker), Key = "worker")]
    public class KeyedWorker : WorkerBase, IKeyedWorker { }

    public class StubHandler : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { ReasonPhrase = nameof(StubHandler) });
    }

    [HttpClientService("https://api.example.com", 12, typeof(StubHandler), DefaultHeaders = new[] { "X-Test=1" })]
    public class CatalogClient
    {
        public CatalogClient(HttpClient http) => Http = http;
        public HttpClient Http { get; }
    }

    [Option("Record")] public record RecordOptions { public string? Label { get; set; } }
}

namespace Other
{
    // Same attribute name, different library.
    [AttributeUsage(AttributeTargets.Class)] public class SingletonServiceAttribute : Attribute { }
    [SingletonService] public class NotOurs { }
}
""";
}
