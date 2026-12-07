using Microsoft.Extensions.DependencyInjection;

using Spectre.Console.Cli;

namespace RedStar.Agent.Infrastructure;

// Same Spectre.Console.Cli <-> Microsoft.Extensions.DependencyInjection bridge as RedStar.Cli's; duplicated
// rather than shared because RedStar.Agent deliberately depends on RedStar.Base only, never on RedStar.Cli.
internal sealed class TypeRegistrar(IServiceCollection services) : ITypeRegistrar
{
    public ITypeResolver Build() => new TypeResolver(services.BuildServiceProvider());

    public void Register(Type service, Type implementation) => services.AddSingleton(service, implementation);

    public void RegisterInstance(Type service, object implementation) => services.AddSingleton(service, implementation);

    public void RegisterLazy(Type service, Func<object> factory) => services.AddSingleton(service, _ => factory());
}

internal sealed class TypeResolver(IServiceProvider provider) : ITypeResolver, IDisposable
{
    public object? Resolve(Type? type) => type == null ? null : provider.GetService(type);

    public void Dispose() => (provider as IDisposable)?.Dispose();
}