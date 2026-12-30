namespace WeaveFleet.Infrastructure.Harnesses.Acp;

/// <summary>Which agent an <see cref="AcpHarnessSession"/> runs, in Fleet's terms: ACP itself doesn't say.</summary>
/// <param name="HarnessType">The harness type its sessions carry ("copilot").</param>
/// <param name="ProviderId">The model provider its models, tokens and context reports go under.</param>
/// <param name="DisplayName">What the user calls it, in the picker and in what Fleet says about it ("GitHub Copilot").</param>
internal sealed record AcpAgentIdentity(string HarnessType, string ProviderId, string DisplayName);
