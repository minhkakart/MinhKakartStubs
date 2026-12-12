using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace DiDecoration.Generators;

[Generator(LanguageNames.CSharp)]
public sealed class DecorationRegistrationGenerator : IIncrementalGenerator
{
    private const string AttributeNamespace = "DiDecoration.Attributes";
    private const string SingletonServiceAttributeName = "SingletonServiceAttribute";
    private const string ScopedServiceAttributeName = "ScopedServiceAttribute";
    private const string TransientServiceAttributeName = "TransientServiceAttribute";
    private const string BackgroundServiceAttributeName = "BackgroundServiceAttribute";
    private const string HttpClientServiceAttributeName = "HttpClientServiceAttribute";
    private const string OptionAttributeName = "OptionAttribute";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var classDecorations = context.SyntaxProvider.CreateSyntaxProvider(
                predicate: static (node, _) => node is ClassDeclarationSyntax { AttributeLists.Count: > 0 } or RecordDeclarationSyntax { AttributeLists.Count: > 0 },
                transform: static (syntaxContext, cancellationToken) => TryCreateClassDecorations(syntaxContext, cancellationToken))
            .Where(static decorations => decorations is not null)
            .Select(static (decorations, _) => decorations!);

        context.RegisterSourceOutput(classDecorations.Collect(), static (sourceContext, decorations) =>
        {
            sourceContext.AddSource(
                "DiDecoration.Generators.DecorationRegistrationGenerator.g.cs",
                SourceText.From(GenerateSource(decorations), Encoding.UTF8));
        });
    }

    private static ClassDecorations? TryCreateClassDecorations(GeneratorSyntaxContext context, CancellationToken cancellationToken)
    {
        if (context.Node is not TypeDeclarationSyntax typeSyntax)
        {
            return null;
        }

        if (context.SemanticModel.GetDeclaredSymbol(typeSyntax, cancellationToken) is not INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false, IsStatic: false } typeSymbol)
        {
            return null;
        }

        var services = ImmutableArray.CreateBuilder<ServiceRegistration>();
        var hostedServices = ImmutableArray.CreateBuilder<HostedServiceRegistration>();
        var httpClients = ImmutableArray.CreateBuilder<HttpClientRegistration>();
        var options = ImmutableArray.CreateBuilder<OptionRegistration>();

        foreach (var attribute in typeSymbol.GetAttributes())
        {
            if (attribute.AttributeClass?.ContainingNamespace?.ToDisplayString() != AttributeNamespace)
            {
                continue;
            }

            var attributeName = attribute.AttributeClass?.Name;
            switch (attributeName)
            {
                case SingletonServiceAttributeName:
                    AddServiceRegistrations(typeSymbol, attribute, "Singleton", services);
                    break;
                case ScopedServiceAttributeName:
                    AddServiceRegistrations(typeSymbol, attribute, "Scoped", services);
                    break;
                case TransientServiceAttributeName:
                    AddServiceRegistrations(typeSymbol, attribute, "Transient", services);
                    break;
                case BackgroundServiceAttributeName:
                    AddHostedServiceRegistration(typeSymbol, attribute, hostedServices);
                    break;
                case HttpClientServiceAttributeName:
                    AddHttpClientRegistration(typeSymbol, attribute, httpClients);
                    break;
                case OptionAttributeName:
                    AddOptionRegistration(typeSymbol, attribute, options);
                    break;
            }
        }

        if (services.Count == 0 && hostedServices.Count == 0 && httpClients.Count == 0 && options.Count == 0)
        {
            return null;
        }

        return new ClassDecorations(
            GetMetadataName(typeSymbol),
            services.ToImmutable(),
            hostedServices.ToImmutable(),
            httpClients.ToImmutable(),
            options.ToImmutable());
    }

    private static void AddServiceRegistrations(
        INamedTypeSymbol implementationType,
        AttributeData attribute,
        string lifetime,
        ImmutableArray<ServiceRegistration>.Builder registrations)
    {
        var serviceTypes = GetTypeArray(attribute, "ServiceTypes");
        if (serviceTypes.Length == 0
            && IsKeyedConstructor(attribute)
            && !attribute.NamedArguments.Any(argument => argument.Key == "ServiceTypes")
            && attribute.ConstructorArguments[1].Value is ITypeSymbol keyedServiceType)
        {
            serviceTypes = [keyedServiceType];
        }

        if (serviceTypes.Length == 0)
        {
            serviceTypes = [implementationType];
        }

        var multiple = GetNamedBool(attribute, "Multiple") ?? false;
        var key = GetServiceKey(attribute);

        foreach (var serviceType in serviceTypes)
        {
            if (serviceType is null)
            {
                continue;
            }

            registrations.Add(new ServiceRegistration(
                ServiceType: GetTypeName(serviceType),
                ImplementationType: GetTypeName(implementationType),
                Lifetime: lifetime,
                Key: key,
                Multiple: multiple));
        }
    }

    private static void AddHostedServiceRegistration(
        INamedTypeSymbol hostedType,
        AttributeData attribute,
        ImmutableArray<HostedServiceRegistration>.Builder registrations)
    {
        var serviceType = GetSingleType(attribute, "ServiceType");
        registrations.Add(new HostedServiceRegistration(
            HostedType: GetTypeName(hostedType),
            ServiceType: serviceType is null ? null : GetTypeName(serviceType),
            Key: GetNamedConstant(attribute, "Key")));
    }

    private static void AddHttpClientRegistration(
        INamedTypeSymbol clientType,
        AttributeData attribute,
        ImmutableArray<HttpClientRegistration>.Builder registrations)
    {
        var baseUrl = GetNamedString(attribute, "BaseUrl") ?? GetConstructorString(attribute, 0);
        var timeoutSeconds = GetNamedInt(attribute, "TimeoutSeconds") ?? GetConstructorInt(attribute, 1) ?? 30;
        var clientName = GetNamedString(attribute, "ClientName");
        var defaultHeaders = GetStringArray(attribute, "DefaultHeaders");
        var handlerTypes = GetTypeArray(attribute, "Handlers");
        if (handlerTypes.Length == 0)
        {
            handlerTypes = GetTypeArray(attribute, "Interceptors");
        }

        registrations.Add(new HttpClientRegistration(
            ClientType: GetTypeName(clientType),
            ClientName: string.IsNullOrWhiteSpace(clientName) ? GetMetadataName(clientType) : clientName!.Trim(),
            BaseUrl: baseUrl,
            TimeoutSeconds: timeoutSeconds,
            DefaultHeaders: defaultHeaders,
            HandlerTypes: handlerTypes.Select(type => GetTypeName(type!)).ToImmutableArray()));
    }

    private static void AddOptionRegistration(
        INamedTypeSymbol optionType,
        AttributeData attribute,
        ImmutableArray<OptionRegistration>.Builder registrations)
    {
        var key = GetConstructorString(attribute, 0) ?? GetNamedString(attribute, "Key");
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        var optionKey = key!;
        registrations.Add(new OptionRegistration(
            OptionType: GetTypeName(optionType),
            Key: optionKey));
    }

    private static ImmutableArray<ITypeSymbol?> GetTypeArray(AttributeData attribute, string namedArgumentName)
    {
        if (attribute.NamedArguments.FirstOrDefault(argument => argument.Key == namedArgumentName).Value is { Kind: TypedConstantKind.Array } namedArray)
        {
            return GetTypes(namedArray);
        }

        foreach (var constructorArgument in attribute.ConstructorArguments)
        {
            if (constructorArgument.Kind == TypedConstantKind.Array)
            {
                return GetTypes(constructorArgument);
            }
        }

        return [];
    }

    private static ImmutableArray<ITypeSymbol?> GetTypes(TypedConstant array)
        => array.IsNull ? [] : array.Values.Select(value => value.Value as ITypeSymbol).ToImmutableArray();

    /// <summary>
    /// Matches the <c>(object key, Type serviceType)</c> constructor; every other service constructor takes no arguments or one array.
    /// </summary>
    private static bool IsKeyedConstructor(AttributeData attribute)
        => attribute.ConstructorArguments.Length == 2;

    private static string? GetServiceKey(AttributeData attribute)
    {
        if (attribute.NamedArguments.Any(argument => argument.Key == "Key"))
        {
            return GetNamedConstant(attribute, "Key");
        }

        return IsKeyedConstructor(attribute) ? FormatConstant(attribute.ConstructorArguments[0]) : null;
    }

    private static string? GetNamedConstant(AttributeData attribute, string namedArgumentName)
        => FormatConstant(attribute.NamedArguments.FirstOrDefault(argument => argument.Key == namedArgumentName).Value);

    /// <summary>
    /// Writes an attribute argument as a C# expression. Numbers keep an explicit cast because a boxed <c>1L</c> is not equal to a boxed <c>1</c>.
    /// </summary>
    private static string? FormatConstant(TypedConstant constant)
    {
        if (constant.Kind is TypedConstantKind.Error or TypedConstantKind.Array || constant.IsNull)
        {
            return null;
        }

        return constant.Kind switch
        {
            TypedConstantKind.Type => $"typeof({GetTypeName((ITypeSymbol)constant.Value!)})",
            TypedConstantKind.Enum => $"({GetTypeName(constant.Type!)})({SymbolDisplay.FormatPrimitive(constant.Value!, quoteStrings: true, useHexadecimalNumbers: false)})",
            _ when constant.Value is string text => FormatStringLiteral(text),
            _ => $"({constant.Type!.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})({SymbolDisplay.FormatPrimitive(constant.Value!, quoteStrings: true, useHexadecimalNumbers: false)})"
        };
    }

    /// <summary>
    /// Returns the same text as <see cref="System.Type.FullName"/>, so generated registrations sort like the runtime scan.
    /// </summary>
    private static string GetMetadataName(INamedTypeSymbol type)
    {
        if (type.ContainingType is not null)
        {
            return $"{GetMetadataName(type.ContainingType)}+{type.MetadataName}";
        }

        return type.ContainingNamespace is { IsGlobalNamespace: false } containingNamespace
            ? $"{containingNamespace.ToDisplayString()}.{type.MetadataName}"
            : type.MetadataName;
    }

    private static ITypeSymbol? GetSingleType(AttributeData attribute, string namedArgumentName)
    {
        if (attribute.NamedArguments.FirstOrDefault(argument => argument.Key == namedArgumentName).Value.Value is ITypeSymbol namedType)
        {
            return namedType;
        }

        return attribute.ConstructorArguments.FirstOrDefault().Value as ITypeSymbol;
    }

    private static string? GetNamedString(AttributeData attribute, string namedArgumentName)
    {
        if (attribute.NamedArguments.FirstOrDefault(argument => argument.Key == namedArgumentName).Value.Value is string value)
        {
            return value;
        }

        return null;
    }

    private static bool? GetNamedBool(AttributeData attribute, string namedArgumentName)
    {
        if (attribute.NamedArguments.FirstOrDefault(argument => argument.Key == namedArgumentName).Value.Value is bool value)
        {
            return value;
        }

        return null;
    }

    private static int? GetNamedInt(AttributeData attribute, string namedArgumentName)
    {
        if (attribute.NamedArguments.FirstOrDefault(argument => argument.Key == namedArgumentName).Value.Value is int value)
        {
            return value;
        }

        return null;
    }

    private static string? GetConstructorString(AttributeData attribute, int index)
        => attribute.ConstructorArguments.Length > index ? attribute.ConstructorArguments[index].Value as string : null;

    private static int? GetConstructorInt(AttributeData attribute, int index)
        => attribute.ConstructorArguments.Length > index && attribute.ConstructorArguments[index].Value is int value ? value : null;

    private static ImmutableArray<string> GetStringArray(AttributeData attribute, string namedArgumentName)
    {
        if (attribute.NamedArguments.FirstOrDefault(argument => argument.Key == namedArgumentName).Value is { Kind: TypedConstantKind.Array } namedArray)
        {
            return namedArray.Values.Select(value => value.Value as string).Where(value => value is not null).Select(value => value!).ToImmutableArray();
        }

        foreach (var constructorArgument in attribute.ConstructorArguments)
        {
            if (constructorArgument.Kind == TypedConstantKind.Array)
            {
                return constructorArgument.Values.Select(value => value.Value as string).Where(value => value is not null).Select(value => value!).ToImmutableArray();
            }
        }

        return [];
    }

    private static string GetTypeName(ITypeSymbol typeSymbol)
    {
        return typeSymbol switch
        {
            IArrayTypeSymbol arrayType => $"{GetTypeName(arrayType.ElementType)}[]",
            IPointerTypeSymbol pointerType => $"{GetTypeName(pointerType.PointedAtType)}*",
            INamedTypeSymbol namedType => GetNamedTypeName(namedType),
            ITypeParameterSymbol typeParameter => typeParameter.Name,
            _ => typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
        };
    }

    private static string GetNamedTypeName(INamedTypeSymbol namedType)
    {
        var builder = new StringBuilder();

        if (namedType.ContainingType is not null)
        {
            builder.Append(GetTypeName(namedType.ContainingType));
            builder.Append('.');
            builder.Append(namedType.Name);
        }
        else
        {
            builder.Append("global::");
            var containingNamespace = namedType.ContainingNamespace;
            if (containingNamespace is not null && !containingNamespace.IsGlobalNamespace)
            {
                builder.Append(containingNamespace.ToDisplayString());
                builder.Append('.');
            }

            builder.Append(namedType.Name);
        }

        if (namedType.IsGenericType)
        {
            var genericArguments = namedType.TypeArguments;
            var isDefinition = namedType.IsDefinition || namedType.IsUnboundGenericType;

            if (isDefinition)
            {
                builder.Append('<');
                builder.Append(string.Join(",", Enumerable.Repeat(string.Empty, namedType.Arity)));
                builder.Append('>');
            }
            else
            {
                builder.Append('<');
                builder.Append(string.Join(", ", genericArguments.Select(argument => argument is null ? string.Empty : GetTypeName(argument))));
                builder.Append('>');
            }
        }

        return builder.ToString();
    }

    private static string GenerateSource(ImmutableArray<ClassDecorations> classDecorations)
    {
        // A partial class is reported once per decorated part. The order decides which implementation wins,
        // so it must match AppUtils.GetClassTypes.
        var classes = classDecorations
            .GroupBy(item => item.MetadataName, StringComparer.Ordinal)
            .Select(group => group.First())
            .OrderBy(item => item.MetadataName, StringComparer.Ordinal)
            .ToImmutableArray();

        var services = classes.SelectMany(item => item.Services).ToImmutableArray();
        var hostedServices = classes.SelectMany(item => item.HostedServices).ToImmutableArray();
        var httpClients = classes.SelectMany(item => item.HttpClients).ToImmutableArray();
        var options = classes.SelectMany(item => item.Options).ToImmutableArray();

        var source = new StringBuilder();
        source.AppendLine("// <auto-generated />");
        source.AppendLine("#nullable enable");
        source.AppendLine();
        source.AppendLine("using global::Microsoft.Extensions.Configuration;");
        source.AppendLine("using global::Microsoft.Extensions.DependencyInjection;");
        source.AppendLine("using global::Microsoft.Extensions.DependencyInjection.Extensions;");
        source.AppendLine("using global::System;");
        source.AppendLine();
        source.AppendLine("namespace DiDecoration.Generated;");
        source.AppendLine();
        source.AppendLine("public static class DecorationRegistrationExtensions");
        source.AppendLine("{");
        AppendRegisterServices(source, services);
        AppendRegisterHostedServices(source, hostedServices);
        AppendRegisterHttpClients(source, httpClients);
        AppendRegisterOptions(source, options);
        AppendRegisterDecorators(source);
        source.AppendLine("}");

        return source.ToString();
    }

    private static void AppendRegisterServices(StringBuilder source, ImmutableArray<ServiceRegistration> services)
    {
        source.AppendLine("    public static global::Microsoft.Extensions.DependencyInjection.IServiceCollection RegisterServicesGenerated(this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)");
        source.AppendLine("    {");
        if (services.IsDefaultOrEmpty)
        {
            source.AppendLine("        return services;");
            source.AppendLine("    }");
            source.AppendLine();
            return;
        }

        foreach (var service in services)
        {
            var key = service.Key is null ? string.Empty : $"{service.Key}, ";
            var descriptor = $"new global::Microsoft.Extensions.DependencyInjection.ServiceDescriptor(typeof({service.ServiceType}), {key}typeof({service.ImplementationType}), global::Microsoft.Extensions.DependencyInjection.ServiceLifetime.{service.Lifetime})";
            source.AppendLine(service.Multiple
                ? $"        services.Add({descriptor});"
                : $"        services.TryAdd({descriptor});");
        }

        source.AppendLine("        return services;");
        source.AppendLine("    }");
        source.AppendLine();
    }

    private static void AppendRegisterHostedServices(StringBuilder source, ImmutableArray<HostedServiceRegistration> hostedServices)
    {
        source.AppendLine("    public static global::Microsoft.Extensions.DependencyInjection.IServiceCollection RegisterHostedServicesGenerated(this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)");
        source.AppendLine("    {");
        foreach (var hostedService in hostedServices)
        {
            if (hostedService.Key is not null)
            {
                source.AppendLine($"        services.AddSingleton<global::Microsoft.Extensions.Hosting.IHostedService>(sp => (global::Microsoft.Extensions.Hosting.IHostedService)sp.GetRequiredKeyedService(typeof({hostedService.ServiceType ?? hostedService.HostedType}), {hostedService.Key}));");
            }
            else if (hostedService.ServiceType is null)
            {
                source.AppendLine($"        services.AddSingleton<global::Microsoft.Extensions.Hosting.IHostedService>(sp => (global::Microsoft.Extensions.Hosting.IHostedService)(sp.GetService(typeof({hostedService.HostedType})) ?? global::Microsoft.Extensions.DependencyInjection.ActivatorUtilities.CreateInstance(sp, typeof({hostedService.HostedType}))));");
            }
            else
            {
                source.AppendLine($"        services.AddSingleton<global::Microsoft.Extensions.Hosting.IHostedService>(sp => (global::Microsoft.Extensions.Hosting.IHostedService)sp.GetRequiredService(typeof({hostedService.ServiceType}))); ");
            }
        }

        source.AppendLine("        return services;");
        source.AppendLine("    }");
        source.AppendLine();
    }

    private static void AppendRegisterHttpClients(StringBuilder source, ImmutableArray<HttpClientRegistration> httpClients)
    {
        source.AppendLine("    public static global::Microsoft.Extensions.DependencyInjection.IServiceCollection RegisterHttpClientsGenerated(this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)");
        source.AppendLine("    {");
        foreach (var httpClient in httpClients)
        {
            source.AppendLine($"        global::Microsoft.Extensions.DependencyInjection.HttpClientFactoryServiceCollectionExtensions.AddHttpClient<{httpClient.ClientType}>(services, {FormatStringLiteral(httpClient.ClientName)}, client =>");
            source.AppendLine("        {");
            if (!string.IsNullOrWhiteSpace(httpClient.BaseUrl))
            {
                source.AppendLine($"            client.BaseAddress = new global::System.Uri({FormatStringLiteral(httpClient.BaseUrl!)});");
            }

            source.AppendLine($"            client.Timeout = global::System.TimeSpan.FromSeconds({httpClient.TimeoutSeconds.ToString(CultureInfo.InvariantCulture)});");
            foreach (var header in httpClient.DefaultHeaders)
            {
                var separatorIndex = header.IndexOf('=');
                if (separatorIndex < 0)
                {
                    separatorIndex = header.IndexOf(':');
                }

                if (separatorIndex <= 0 || separatorIndex == header.Length - 1)
                {
                    continue;
                }

                var headerName = header.Substring(0, separatorIndex).Trim();
                var headerValue = header.Substring(separatorIndex + 1).Trim();
                source.AppendLine($"            client.DefaultRequestHeaders.TryAddWithoutValidation({FormatStringLiteral(headerName)}, {FormatStringLiteral(headerValue)});");
            }
            source.AppendLine("        })");

            foreach (var handlerType in httpClient.HandlerTypes)
            {
                source.AppendLine($"            .AddHttpMessageHandler(sp => sp.GetService<{handlerType}>() ?? global::Microsoft.Extensions.DependencyInjection.ActivatorUtilities.CreateInstance<{handlerType}>(sp))");
            }

            source.AppendLine("            ;");
        }

        source.AppendLine("        return services;");
        source.AppendLine("    }");
        source.AppendLine();
    }

    private static void AppendRegisterOptions(StringBuilder source, ImmutableArray<OptionRegistration> options)
    {
        source.AppendLine("    public static global::Microsoft.Extensions.DependencyInjection.IServiceCollection RegisterOptionsGenerated(this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services, global::Microsoft.Extensions.Configuration.IConfiguration configuration)");
        source.AppendLine("    {");
        foreach (var option in options)
        {
            source.AppendLine($"        services.Configure<{option.OptionType}>(configuration.GetSection({FormatStringLiteral(option.Key)}));");
        }

        source.AppendLine("        return services;");
        source.AppendLine("    }");
        source.AppendLine();
    }

    private static void AppendRegisterDecorators(StringBuilder source)
    {
        source.AppendLine("    public static global::Microsoft.Extensions.DependencyInjection.IServiceCollection RegisterDecoratorsGenerated(this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services, global::Microsoft.Extensions.Configuration.IConfiguration? configuration = null)");
        source.AppendLine("    {");
        source.AppendLine("        services.RegisterServicesGenerated();");
        source.AppendLine("        services.RegisterHostedServicesGenerated();");
        source.AppendLine("        services.RegisterHttpClientsGenerated();");
        source.AppendLine("        if (configuration is not null)");
        source.AppendLine("        {");
        source.AppendLine("            services.RegisterOptionsGenerated(configuration);");
        source.AppendLine("        }");
        source.AppendLine();
        source.AppendLine("        return services;");
        source.AppendLine("    }");
    }

    private static string FormatStringLiteral(string value)
        => SymbolDisplay.FormatLiteral(value, true);

    private sealed record ClassDecorations(
        string MetadataName,
        ImmutableArray<ServiceRegistration> Services,
        ImmutableArray<HostedServiceRegistration> HostedServices,
        ImmutableArray<HttpClientRegistration> HttpClients,
        ImmutableArray<OptionRegistration> Options);

    private sealed record ServiceRegistration(
        string ServiceType,
        string ImplementationType,
        string Lifetime,
        string? Key,
        bool Multiple);

    private sealed record HostedServiceRegistration(
        string HostedType,
        string? ServiceType,
        string? Key);

    private sealed record HttpClientRegistration(
        string ClientType,
        string ClientName,
        string? BaseUrl,
        int TimeoutSeconds,
        ImmutableArray<string> DefaultHeaders,
        ImmutableArray<string> HandlerTypes);

    private sealed record OptionRegistration(
        string OptionType,
        string Key);
}





