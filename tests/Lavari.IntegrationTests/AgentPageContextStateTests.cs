using Lavari.Contracts.Agent;
using Lavari.Web.Services;
using Xunit;

namespace Lavari.IntegrationTests;

public sealed class AgentPageContextStateTests
{
    [Fact]
    public void StalePageCannotReplaceNewerContext()
    {
        var state = new AgentPageContextState();
        var oldGeneration = state.Reset(new AgentPageContextDto { PageKind = "Job", JobId = Guid.NewGuid() });
        var product = Guid.NewGuid();
        var currentGeneration = state.Reset(new AgentPageContextDto { PageKind = "Products", ProductId = product });
        state.Publish(oldGeneration, new AgentPageContextDto { PageKind = "Home" });
        Assert.Equal("Products", state.Current.PageKind);
        Assert.Equal(product, state.Current.ProductId);

        state.Publish(currentGeneration, new AgentPageContextDto { PageKind = "Products", ActiveSection = "catalog", ProductId = product });
        Assert.Equal("catalog", state.Current.ActiveSection);
    }

    [Fact]
    public void ResetDropsPriorIdentifiers()
    {
        var state = new AgentPageContextState();
        state.Reset(new AgentPageContextDto { PageKind = "Job", JobId = Guid.NewGuid(), FocusedLineItemId = Guid.NewGuid() });
        state.Reset(new AgentPageContextDto { PageKind = "Clients" });
        Assert.Null(state.Current.JobId);
        Assert.Null(state.Current.FocusedLineItemId);
    }
}
