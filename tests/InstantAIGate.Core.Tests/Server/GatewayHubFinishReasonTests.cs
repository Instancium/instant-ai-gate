namespace InstantAIGate.Core.Tests.Server;

using InstantAIGate.Core.Dtos.Config;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Session;
using InstantAIGate.Core.Exceptions;
using InstantAIGate.Core.Interfaces.Inference;
using InstantAIGate.Core.Interfaces.Infrastructure;
using InstantAIGate.Server.Configuration;
using InstantAIGate.Server.Hubs;
using InstantAIGate.Server.Services.Workers;
using InstantAIGate.SSR.Contracts;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Xunit;

/// <summary>
/// Unit tests for <see cref="GatewayHub"/> covering Wave 2 wire contracts:
/// finish-reason propagation (<c>stop</c>, <c>length</c>, <c>repetition_loop</c>, <c>cancelled</c>),
/// G1 <c>CancelGeneration</c>, G2 session-addressed <see cref="GatewayErrorEnvelope"/> classification,
/// and G3 <c>DecodeSessionMessages</c> prefill + remote <see cref="ImageFileContent"/> rejection.
/// </summary>
public sealed class GatewayHubFinishReasonTests
{
    [Theory]
    [InlineData("length")]
    [InlineData("repetition_loop")]
    [InlineData("stop")]
    [InlineData("cancelled")]
    public async Task SendPromptDelta_DetailedEngineEmitsTerminalReason_PropagatesExactFinishReason(string expectedReason)
    {
        const string sessionId = "finish-reason-session";
        var received = new List<SessionTokenDelta>();
        var mockEngine = new Mock<IInferenceEngine>();
        mockEngine.As<IDetailedInferenceEngine>()
            .Setup(e => e.StreamDeltaEventsAsync(sessionId, It.IsAny<ChatMessage>(), null, It.IsAny<CancellationToken>()))
            .Returns(EmitDeltasAsync(sessionId, expectedReason));

        var hub = CreateHub(mockEngine.Object, received);
        await hub.SendPromptDelta(sessionId, new ChatMessage("user", "generate release notes"));

        Assert.Equal(2, received.Count);
        Assert.Equal("partial output", received[0].Content);
        Assert.False(received[0].IsDone);
        Assert.True(received[1].IsDone);
        Assert.Equal(expectedReason, received[1].FinishReason);
    }

    [Fact]
    public async Task CancelGeneration_DelegatesToSessionManagerWithoutDestroyingSession()
    {
        const string sessionId = "cancel-session-1";
        var mockSessionManager = new Mock<ISessionInferenceManager>();
        mockSessionManager
            .Setup(s => s.CancelActiveGeneration(sessionId))
            .Returns(true);

        var hub = CreateHub(new Mock<IInferenceEngine>().Object, sessionManager: mockSessionManager.Object);
        await hub.CancelGeneration(sessionId);

        mockSessionManager.Verify(s => s.CancelActiveGeneration(sessionId), Times.Once);
        mockSessionManager.Verify(
            s => s.ReleaseSessionAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task CancelGeneration_WithEmptySessionId_DoesNotInvokeSessionManager()
    {
        var mockSessionManager = new Mock<ISessionInferenceManager>();
        var hub = CreateHub(new Mock<IInferenceEngine>().Object, sessionManager: mockSessionManager.Object);

        await hub.CancelGeneration("   ");

        mockSessionManager.Verify(s => s.CancelActiveGeneration(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task SendPromptDelta_WhenSessionMissing_EmitsSessionNotFoundEnvelope()
    {
        const string sessionId = "missing-session";
        var errors = new List<GatewayErrorEnvelope>();
        var mockEngine = new Mock<IInferenceEngine>();
        mockEngine.As<IDetailedInferenceEngine>()
            .Setup(e => e.StreamDeltaEventsAsync(sessionId, It.IsAny<ChatMessage>(), null, It.IsAny<CancellationToken>()))
            .Throws(new KeyNotFoundException($"Active session '{sessionId}' was not found."));

        var hub = CreateHub(mockEngine.Object, errorSink: errors);
        await hub.SendPromptDelta(sessionId, new ChatMessage("user", "hello"));

        var envelope = Assert.Single(errors);
        Assert.Equal(sessionId, envelope.SessionId);
        Assert.Equal(GatewayErrorCode.SessionNotFound, envelope.Code);
        Assert.Contains(sessionId, envelope.Message);
    }

    [Fact]
    public async Task SendPromptDelta_WhenQueueFull_EmitsQueueFullEnvelope()
    {
        const string sessionId = "queued-session";
        var errors = new List<GatewayErrorEnvelope>();
        var mockEngine = new Mock<IInferenceEngine>();
        mockEngine.As<IDetailedInferenceEngine>()
            .Setup(e => e.StreamDeltaEventsAsync(sessionId, It.IsAny<ChatMessage>(), null, It.IsAny<CancellationToken>()))
            .Throws(new QueueFullException(16));

        var hub = CreateHub(mockEngine.Object, errorSink: errors);
        await hub.SendPromptDelta(sessionId, new ChatMessage("user", "hello"));

        var envelope = Assert.Single(errors);
        Assert.Equal(sessionId, envelope.SessionId);
        Assert.Equal(GatewayErrorCode.QueueFull, envelope.Code);
    }

    [Fact]
    public async Task ShiftSessionCache_WhenUnsupported_EmitsUnsupportedOperationEnvelope()
    {
        const string sessionId = "fa-session";
        var errors = new List<GatewayErrorEnvelope>();
        var mockSessionManager = new Mock<ISessionInferenceManager>();
        mockSessionManager
            .Setup(s => s.ShiftMemoryRangeAsync(sessionId, 10, 20, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NotSupportedException("FlashAttention disables physical shift."));

        var hub = CreateHub(
            new Mock<IInferenceEngine>().Object,
            errorSink: errors,
            sessionManager: mockSessionManager.Object);

        await hub.ShiftSessionCache(sessionId, 10, 20);

        var envelope = Assert.Single(errors);
        Assert.Equal(sessionId, envelope.SessionId);
        Assert.Equal(GatewayErrorCode.UnsupportedOperation, envelope.Code);
    }

    [Fact]
    public async Task RollbackSession_WhenPositionOutOfRange_EmitsInvalidArgumentEnvelope()
    {
        const string sessionId = "rollback-session";
        var errors = new List<GatewayErrorEnvelope>();
        var mockSessionManager = new Mock<ISessionInferenceManager>();
        mockSessionManager
            .Setup(s => s.RollbackToPositionAsync(sessionId, 999, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ArgumentOutOfRangeException("targetTokenPosition", "Invalid rollback offset."));

        var hub = CreateHub(
            new Mock<IInferenceEngine>().Object,
            errorSink: errors,
            sessionManager: mockSessionManager.Object);

        await hub.RollbackSession(sessionId, 999);

        var envelope = Assert.Single(errors);
        Assert.Equal(sessionId, envelope.SessionId);
        Assert.Equal(GatewayErrorCode.InvalidArgument, envelope.Code);
    }

    [Fact]
    public async Task DecodeSessionMessages_ValidMessages_DelegatesToInferenceEngine()
    {
        const string sessionId = "decode-session";
        IReadOnlyList<ChatMessage> messages =
        [
            new ChatMessage("user", "question"),
            new ChatMessage("assistant", "answer")
        ];

        var mockEngine = new Mock<IInferenceEngine>();
        mockEngine
            .Setup(e => e.DecodeMessagesAsync(sessionId, messages, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var hub = CreateHub(mockEngine.Object);
        await hub.DecodeSessionMessages(sessionId, messages);

        mockEngine.Verify(
            e => e.DecodeMessagesAsync(sessionId, messages, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task DecodeSessionMessages_WithImageFileContent_ThrowsHubExceptionWithoutDecoding()
    {
        const string sessionId = "decode-lfi-session";
        var malicious = new ChatMessage("user", new List<MessageContent>
        {
            new ImageFileContent("/etc/passwd"),
            new TextContent("redecode")
        });

        var mockEngine = new Mock<IInferenceEngine>();
        var hub = CreateHub(mockEngine.Object);

        var ex = await Assert.ThrowsAsync<HubException>(
            () => hub.DecodeSessionMessages(sessionId, [malicious]));

        Assert.Contains("ImageFileContent is not permitted", ex.Message);
        mockEngine.Verify(
            e => e.DecodeMessagesAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<ChatMessage>>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task DecodeSessionMessages_OnContextOverflow_EmitsOverflowReportAndErrorEnvelope()
    {
        const string sessionId = "decode-overflow-session";
        var errors = new List<GatewayErrorEnvelope>();
        var overflows = new List<ContextOverflowReport>();
        var mockEngine = new Mock<IInferenceEngine>();
        mockEngine
            .Setup(e => e.DecodeMessagesAsync(sessionId, It.IsAny<IReadOnlyList<ChatMessage>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ContextOverflowException(sessionId, 3900, 300, 0, 4096));

        var hub = CreateHub(mockEngine.Object, errorSink: errors, overflowSink: overflows);
        await hub.DecodeSessionMessages(sessionId, [new ChatMessage("user", "large")]);

        var report = Assert.Single(overflows);
        Assert.Equal(sessionId, report.SessionId);
        Assert.Equal(4096, report.ContextSize);

        var envelope = Assert.Single(errors);
        Assert.Equal(sessionId, envelope.SessionId);
        Assert.Equal(GatewayErrorCode.ContextOverflow, envelope.Code);
    }

    private static async IAsyncEnumerable<SessionTokenDelta> EmitDeltasAsync(
        string sessionId,
        string finishReason,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        yield return new SessionTokenDelta(sessionId, "partial output");
        yield return new SessionTokenDelta(sessionId, string.Empty, IsDone: true, FinishReason: finishReason);
        await Task.CompletedTask;
    }

    private static GatewayHub CreateHub(
        IInferenceEngine engine,
        List<SessionTokenDelta>? tokenSink = null,
        List<GatewayErrorEnvelope>? errorSink = null,
        List<ContextOverflowReport>? overflowSink = null,
        ISessionInferenceManager? sessionManager = null)
    {
        var config = new ConfigurationBuilder().Build();
        var storage = Options.Create(new StorageSettings { ModelsDirectory = Path.GetTempPath() });
        var downloadChannel = Channel.CreateUnbounded<DownloadJob>();
        var profilePolicy = new HardwareProfilePolicy(config, NullLogger<HardwareProfilePolicy>.Instance);
        var hub = new GatewayHub(
            sessionManager ?? new Mock<ISessionInferenceManager>().Object,
            engine,
            new Mock<IModelManager>().Object,
            new Mock<IModelCatalogService>().Object,
            new Mock<IQueueManager>().Object,
            config,
            storage,
            downloadChannel.Writer,
            new Mock<IGatewayStateManager>().Object,
            new Mock<IHardwareTelemetryProvider>().Object,
            new Mock<IEmbeddingModelResolver>().Object,
            profilePolicy,
            NullLogger<GatewayHub>.Instance);

        var mockCaller = new Mock<IGatewayHubClient>();
        mockCaller
            .Setup(c => c.ReceiveTokenDelta(It.IsAny<SessionTokenDelta>()))
            .Callback<SessionTokenDelta>(d => tokenSink?.Add(d))
            .Returns(Task.CompletedTask);
        mockCaller
            .Setup(c => c.ReceiveError(It.IsAny<GatewayErrorEnvelope>()))
            .Callback<GatewayErrorEnvelope>(e => errorSink?.Add(e))
            .Returns(Task.CompletedTask);
        mockCaller
            .Setup(c => c.ReceiveContextOverflow(It.IsAny<ContextOverflowReport>()))
            .Callback<ContextOverflowReport>(r => overflowSink?.Add(r))
            .Returns(Task.CompletedTask);

        var mockClients = new Mock<IHubCallerClients<IGatewayHubClient>>();
        mockClients.SetupGet(c => c.Caller).Returns(mockCaller.Object);
        var mockContext = new Mock<HubCallerContext>();
        mockContext.SetupGet(c => c.ConnectionId).Returns("test-conn");
        mockContext.SetupGet(c => c.ConnectionAborted).Returns(CancellationToken.None);
        hub.Clients = mockClients.Object;
        hub.Context = mockContext.Object;
        return hub;
    }
}
