namespace InstantAIGate.Client.Tests.Context;

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using InstantAIGate.Client.Chat;
using InstantAIGate.Client.Configuration;
using InstantAIGate.Client.Telemetry;
using InstantAIGate.Client.Transport;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Status;
using Microsoft.AspNetCore.SignalR.Client;

/// <summary>
/// Chat client stub recording submitted messages so surgery re-warm sequences can be asserted.
/// WHY NO STRATEGY WIRING: surgery interacts with the client only through its public contract;
/// driving ledger hooks here would hide missing observer notifications instead of exposing them.
/// </summary>
internal sealed class FakeChatClient : IChatClient
{
    public List<ChatMessage> Sent { get; } = [];

    public string SessionId { get; init; } = "surgery-session";

    public string Response { get; init; } = "acknowledged";

    public Task<string> CompleteAsync(ChatMessage message, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Sent.Add(message);
        return Task.FromResult(Response);
    }

    public Task StreamAsync(ChatMessage message, Func<string, Task> onToken, CancellationToken cancellationToken = default)
    {
        Sent.Add(message);
        return onToken(Response);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Connection identity stub; surgery resolves the session-commands seam through an injected
/// factory, so no real transport is required.
/// </summary>
internal sealed class FakeSurgeryConnection : IGatewayConnection
{
    public GatewayOptions Options { get; } = new()
    {
        BaseUrl = "http://localhost",
        ApiKey = "stub",
        ClientId = "surgery"
    };

    public Task<HubConnection> GetConnectedHubAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<HubConnection>(null!);

    public Task EnsureReadyAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Telemetry stub exposing a configurable hardware profile for mechanism-selection tests.
/// </summary>
internal sealed class FakeSurgeryTelemetry : IGatewayTelemetryClient
{
    public NativeModelDetails Details { get; set; } = new()
    {
        RepoId = "stub-model",
        ContextSize = 4096,
        GpuLayers = 0,
        FlashAttention = false
    };

    public Task<GatewayStatusDetails> GetGatewayStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new GatewayStatusDetails { Status = GatewayOperationalStatus.Ready });

    public Task<NativeModelDetails> GetActiveModelDetailsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Details);

    public Task<IReadOnlyList<NativeModelDetails>> GetLoadedModelsDetailsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<NativeModelDetails>>([Details]);

    public Task<int> GetSessionTokenCountAsync(string sessionId, CancellationToken cancellationToken = default) =>
        Task.FromResult(0);
}

/// <summary>
/// Map-Reduce stub capturing the distillation request and returning a deterministic summary.
/// </summary>
internal sealed class FakeMapReduceClient : IChatMapReduceClient
{
    public ChatMapReduceRequest? LastRequest { get; private set; }

    public string Summary { get; init; } = "distilled context";

    public Task<string> CompleteAsync(ChatMapReduceRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LastRequest = request;
        return Task.FromResult(Summary);
    }

    public async IAsyncEnumerable<string> StreamAsync(
        ChatMapReduceRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        LastRequest = request;
        yield return Summary;
        await Task.CompletedTask;
    }
}
