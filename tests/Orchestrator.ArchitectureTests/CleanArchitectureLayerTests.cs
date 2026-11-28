using NetArchTest.Rules;
using Orchestrator.Application;
using Orchestrator.Domain.Common;
using Orchestrator.Infrastructure.Persistence;
using Xunit;

namespace Orchestrator.ArchitectureTests;

public sealed class CleanArchitectureLayerTests
{
    [Fact]
    public void Domain_Should_Not_HaveDependencyOnAnyOtherLayer()
    {
        var domainAssembly = typeof(Entity<>).Assembly;

        var result = Types.InAssembly(domainAssembly)
            .ShouldNot()
            .HaveDependencyOnAny("Orchestrator.Application", "Orchestrator.Infrastructure", "Orchestrator.Api")
            .GetResult();

        Assert.True(result.IsSuccessful);
    }

    [Fact]
    public void Application_Should_Not_HaveDependencyOnInfrastructureOrApi()
    {
        var applicationAssembly = typeof(Orchestrator.Application.DependencyInjection).Assembly;

        var result = Types.InAssembly(applicationAssembly)
            .ShouldNot()
            .HaveDependencyOnAny("Orchestrator.Infrastructure", "Orchestrator.Api")
            .GetResult();

        Assert.True(result.IsSuccessful);
    }

    [Fact]
    public void Infrastructure_Should_Not_HaveDependencyOnApi()
    {
        var infrastructureAssembly = typeof(InMemoryDataStore).Assembly;

        var result = Types.InAssembly(infrastructureAssembly)
            .ShouldNot()
            .HaveDependencyOn("Orchestrator.Api")
            .GetResult();

        Assert.True(result.IsSuccessful);
    }
}
