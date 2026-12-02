namespace InstantAIGate.Client.Tests.Context;

using InstantAIGate.Client.Context;
using Microsoft.AspNetCore.SignalR.Client;

/// <summary>
/// Minimal session scope stub for strategy unit tests.
/// WHY A NULL HUB: strategies under test dispatch every lifecycle RPC through the injected
/// <see cref="IGatewaySessionCommands"/> seam and never touch the transport handle, so a null
/// hub keeps the stub allocation-free and makes any accidental hub usage fail fast instead of
/// silently bypassing the seam.
/// </summary>
internal sealed class TestChatSessionScope : IChatSessionScope
{
    /// <summary>
    /// Initializes a new instance of the <see cref="TestChatSessionScope"/> class.
    /// </summary>
    /// <param name="sessionId">The session identifier observed by assertions.</param>
    /// <param name="repoId">The target model repository identifier, or empty for the primary model.</param>
    public TestChatSessionScope(string sessionId, string repoId = "")
    {
        SessionId = sessionId;
        RepoId = repoId;
    }

    /// <inheritdoc />
    public string SessionId { get; }

    /// <inheritdoc />
    public string RepoId { get; }

    /// <inheritdoc />
    public HubConnection Hub => null!;
}
