namespace InstantAIGate.Client.Tests.Chat;

using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using InstantAIGate.Client.Chat;
using InstantAIGate.Client.Context;
using InstantAIGate.Client.Tests.Transport;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Session;
using InstantAIGate.Core.Exceptions;

/// <summary>
/// Transport-level regression suite for large streaming responses and mid-stream truncation.
/// WHY THESE TESTS: long generations (e.g., release changelogs exceeding 4,000+ characters)
/// must either deliver every delta intact or fail loudly when the server aborts, closes the
/// session, overflows context, or violates the terminal-marker contract. Passing here isolates
/// truncation defects to the server/native inference layer rather than the SignalR client SDK.
/// </summary>
public sealed class GatewayChatClientLargeStreamTests
{
    private const string SampleChunk = "| Maintenance | `GatewayChatClient` | Delta fragment payload |\n";

    [Fact]
    public async Task StreamAsync_LargeResponseExceedingTypicalTruncationSize_DeliversFullTextWithoutLoss()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();

        // > 9,000 chars across 1,500+ small token deltas to exceed the observed ~4,332-char cutoff.
        const int deltaCount = 1_600;
        var expected = new StringBuilder(deltaCount * 6);
        string[] deltas = new string[deltaCount];
        for (int i = 0; i < deltaCount; i++)
        {
            string fragment = $"tok{i:D4} ";
            deltas[i] = fragment;
            expected.Append(fragment);
        }

        fixture.Script.PromptHandler = async (hub, sessionId, _) =>
        {
            foreach (string fragment in deltas)
            {
                await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, fragment));
            }

            await hub.Clients.Caller.ReceiveTokenDelta(
                new SessionTokenDelta(sessionId, string.Empty, true, "stop"));
        };

        await using var client = await fixture.CreateChatClientAsync(new StatelessChatContextStrategy(), ct);
        string actual = await client.CompleteAsync("generate large changelog", ct);

        Assert.Equal(expected.Length, actual.Length);
        Assert.Equal(expected.ToString(), actual);
    }

    [Fact]
    public async Task StreamAsync_AbruptServerReturnWithoutTerminalMarkerAfterLargeOutput_ThrowsIOException()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();

        const int partialChunks = 80; // ~5,040 chars emitted before abrupt stop without IsDone.
        fixture.Script.PromptHandler = async (hub, sessionId, _) =>
        {
            for (int i = 0; i < partialChunks; i++)
            {
                await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, SampleChunk));
            }

            // Intentionally return without emitting IsDone to simulate an abrupt truncation.
        };

        var connection = await fixture.CreateSharedConnectionAsync(ct);
        connection.Options.StreamCompletionGracePeriod = TimeSpan.FromMilliseconds(200);
        await using var client = fixture.CreateChatClientOn(connection, new StatelessChatContextStrategy());

        var received = new StringBuilder();
        var exception = await Assert.ThrowsAsync<IOException>(() =>
            client.StreamAsync(
                new ChatMessage("user", "generate large changelog"),
                token =>
                {
                    received.Append(token);
                    return Task.CompletedTask;
                },
                ct));

        Assert.Equal(partialChunks * SampleChunk.Length, received.Length);
        Assert.Contains("without a terminal stream marker", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamAsync_SessionClosedMidLargeStream_ThrowsIOExceptionInsteadOfSilentTruncation()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();

        const int partialChunks = 70; // ~4,410 chars emitted before server-side session eviction.
        fixture.Script.PromptHandler = async (hub, sessionId, _) =>
        {
            for (int i = 0; i < partialChunks; i++)
            {
                await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, SampleChunk));
            }

            await hub.Clients.Caller.ReceiveSessionClosed(sessionId);
        };

        await using var client = await fixture.CreateChatClientAsync(new StatelessChatContextStrategy(), ct);

        var received = new StringBuilder();
        await Assert.ThrowsAsync<IOException>(() =>
            client.StreamAsync(
                new ChatMessage("user", "generate large changelog"),
                token =>
                {
                    received.Append(token);
                    return Task.CompletedTask;
                },
                ct));

        Assert.Equal(partialChunks * SampleChunk.Length, received.Length);
    }

    [Fact]
    public async Task StreamAsync_ContextOverflowMidLargeStream_ThrowsContextOverflowException()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();

        const int partialChunks = 70;
        fixture.Script.PromptHandler = async (hub, sessionId, _) =>
        {
            for (int i = 0; i < partialChunks; i++)
            {
                await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, SampleChunk));
            }

            await hub.Clients.Caller.ReceiveContextOverflow(
                new ContextOverflowReport(sessionId, 4096, 0, 1, 4096));
        };

        await using var client = await fixture.CreateChatClientAsync(new StatelessChatContextStrategy(), ct);

        var received = new StringBuilder();
        var exception = await Assert.ThrowsAsync<ContextOverflowException>(() =>
            client.StreamAsync(
                new ChatMessage("user", "generate large changelog"),
                token =>
                {
                    received.Append(token);
                    return Task.CompletedTask;
                },
                ct));

        Assert.Equal(partialChunks * SampleChunk.Length, received.Length);
        Assert.Equal(4096, exception.ContextSize);
    }

    [Fact]
    public async Task CompleteDetailedAsync_ServerReportsLengthFinishReason_PreservesTruncationMetadata()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = new StreamingGatewayFixture();

        const int partialChunks = 70;
        fixture.Script.PromptHandler = async (hub, sessionId, _) =>
        {
            for (int i = 0; i < partialChunks; i++)
            {
                await hub.Clients.Caller.ReceiveTokenDelta(new SessionTokenDelta(sessionId, SampleChunk));
            }

            await hub.Clients.Caller.ReceiveTokenDelta(
                new SessionTokenDelta(sessionId, string.Empty, true, "length"));
        };

        await using var client = await fixture.CreateChatClientAsync(new ConversationalChatContextStrategy(), ct);
        fixture.Script.SetTokenCount(client.SessionId, 4096);

        ChatTurnResult result = await client.CompleteDetailedAsync(
            new ChatMessage("user", "generate large changelog"),
            ct);

        Assert.Equal(partialChunks * SampleChunk.Length, result.Text.Length);
        Assert.Equal("length", result.FinishReason);
        Assert.Equal(4096, result.PastTokens);
    }
}