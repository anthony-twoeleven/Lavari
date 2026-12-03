using Lavari.Contracts.Agent;

namespace Lavari.Web.Services;

public sealed class AgentPageContextState
{
    private long _generation;
    public long Generation => _generation;
    public AgentPageContextDto Current { get; private set; } = new();
    public event Action? Changed;

    public long Reset(AgentPageContextDto context)
    {
        _generation++;
        Current = context;
        Changed?.Invoke();
        return _generation;
    }

    public void Publish(long generation, AgentPageContextDto context)
    {
        if (generation != _generation) return;
        Current = context;
        Changed?.Invoke();
    }
}
