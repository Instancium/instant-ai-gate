namespace InstantAIGate.Client.Tests.Chat;

using System;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Client.Chat;
using InstantAIGate.Client.Context;
using InstantAIGate.Client.Tests.Transport;
using InstantAIGate.Core.Dtos.Inference;

/// <summary>
/// Contract tests for the diagnostics opt-in accessor: capability detection must be exact and
/// unsupported implementations must fail fast instead of degrading silently.
/// </summary>
public sealed class ChatDiagnosticsClientExtensionsTests
{
    [Fact]
    public async Task AsDiagnostics_OnGatewayChatClient_ReturnsSameInstance()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();
        await using var client = await fixture.CreateChatClientAsync(new StatelessChatContextStrategy(), ct);

        IChatDiagnosticsClient diagnostics = client.AsDiagnostics();

        Assert.Same(client, diagnostics);
        Assert.Equal(client.SessionId, diagnostics.SessionId);
    }

    [Fact]
    public void AsDiagnostics_OnUnsupportedClient_ThrowsNotSupportedException()
    {
        var client = new UnsupportedChatClient();

        Assert.Throws<NotSupportedException>(() => client.AsDiagnostics());
        Assert.False(client.SupportsDiagnostics());
    }

    [Fact]
    public async Task SupportsDiagnostics_OnGatewayChatClient_ReturnsTrue()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();
        await using var client = await fixture.CreateChatClientAsync(new StatelessChatContextStrategy(), ct);

        Assert.True(client.SupportsDiagnostics());
    }

    /// <summary>
    /// Minimal non-diagnostics client stub proving the capability check is behavioral, not nominal.
    /// </summary>
    private sealed class UnsupportedChatClient : IChatClient
    {
        public string SessionId => "unsupported";

        public Task<string> CompleteAsync(ChatMessage message, CancellationToken cancellationToken = default) =>
            Task.FromResult(string.Empty);

        public Task StreamAsync(
            ChatMessage message,
            Func<string, Task> onToken,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
