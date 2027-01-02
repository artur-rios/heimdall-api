using ArturRios.Heimdall.Command.Services;

namespace ArturRios.Heimdall.Command.Tests.Support;

/// <summary><see cref="IServerErrorExplainer" /> that records the reasons a handler gave.</summary>
public sealed class RecordingServerErrorExplainer : IServerErrorExplainer
{
    public List<string> Reasons { get; } = [];

    public void Explain(string reason) => Reasons.Add(reason);
}
