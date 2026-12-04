namespace InstantAIGate.Cli.Core;

using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Session;
using InstantAIGate.Core.Dtos.Status;
using InstantAIGate.Core.Exceptions;
using InstantAIGate.SSR.Dtos;
using Microsoft.AspNetCore.SignalR.Client;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

public sealed class RemoteGatewayClient : IGatewayClient, IAsyncDisposable
{
    private static readonly TimeSpan CancelNotificationTimeout = TimeSpan.FromSeconds(2);

    private readonly HttpClient _httpClient;
    private readonly string _baseUrl;
    private readonly string _hubUrl;
    private readonly string _apiKey;
    private HubConnection? _hubConnection;
    private readonly SemaphoreSlim _connectionLock = new(1, 1);

    private Action<InferenceMetrics>? _onMetricsCallback;
    private Action<DownloadProgress>? _onDownloadProgressCallback;
    private readonly ConcurrentDictionary<string, Channel<string>> _activeChannels = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _activeCompletions = new();
    private readonly ConcurrentDictionary<string, bool> _joinedSessions = new();

    public event Action<int>? QueuePositionReceived;
    public event Action<string, string, string>? LogReceived;
    public event Action<DownloadProgress>? DownloadProgressReceived;
    public event Action<GatewayStatusDetails>? GatewayStatusReceived;

    public RemoteGatewayClient(HttpClient httpClient, string baseUrl, string hubUrl, string apiKey)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _baseUrl = baseUrl?.TrimEnd('/') ?? throw new ArgumentNullException(nameof(baseUrl));
        _hubUrl = string.IsNullOrWhiteSpace(hubUrl) ? $"{_baseUrl}/hub/gateway" : hubUrl;
        _apiKey = apiKey ?? string.Empty;

        if (_httpClient.BaseAddress == null)
        {
            _httpClient.BaseAddress = new Uri(_baseUrl);
        }
    }

    private void AbortAllActiveStreams(Exception exception)
    {
        foreach (var kvp in _activeChannels)
        {
            kvp.Value.Writer.TryComplete(exception);
        }

        foreach (var kvp in _activeCompletions)
        {
            kvp.Value.TrySetException(exception);
        }

        _activeChannels.Clear();
        _activeCompletions.Clear();
    }

    private void RegisterHubEventHandlers(HubConnection connection)
    {
        connection.Closed += ex =>
        {
            _joinedSessions.Clear();
            var error = ex ?? new InvalidOperationException("Underlying transport connection was closed.");
            AbortAllActiveStreams(error);
            return Task.CompletedTask;
        };

        connection.Reconnected += _ =>
        {
            _joinedSessions.Clear();
            AbortAllActiveStreams(new InvalidOperationException(
                "SignalR transport was re-established after a failure. " +
                "In-flight generation state was lost; please retry the request."));
            return Task.CompletedTask;
        };

        connection.On<SessionTokenDelta>("ReceiveTokenDelta", delta =>
        {
            if (_activeChannels.TryGetValue(delta.SessionId, out var channel))
            {
                if (delta.IsDone)
                {
                    channel.Writer.TryComplete();
                    if (_activeCompletions.TryGetValue(delta.SessionId, out var tcs))
                    {
                        tcs.TrySetResult();
                    }
                }
                else if (!string.IsNullOrEmpty(delta.Content))
                {
                    channel.Writer.TryWrite(delta.Content);
                }
            }
        });

        connection.On<GatewayErrorEnvelope>("ReceiveError", envelope =>
        {
            var exception = GatewayOperationException.FromEnvelope(envelope);
            if (!string.IsNullOrWhiteSpace(envelope.SessionId))
            {
                if (_activeChannels.TryGetValue(envelope.SessionId, out var channel))
                {
                    channel.Writer.TryComplete(exception);
                }

                if (_activeCompletions.TryGetValue(envelope.SessionId, out var tcs))
                {
                    tcs.TrySetException(exception);
                }

                return;
            }

            AbortAllActiveStreams(exception);
        });

        connection.On<ContextOverflowReport>("ReceiveContextOverflow", report =>
        {
            var overflow = report.ToException();
            if (_activeChannels.TryGetValue(report.SessionId, out var channel))
            {
                channel.Writer.TryComplete(overflow);
            }

            if (_activeCompletions.TryGetValue(report.SessionId, out var tcs))
            {
                tcs.TrySetException(overflow);
            }
        });

        connection.On<string>("ReceiveSessionClosed", sessionId =>
        {
            if (_activeChannels.TryRemove(sessionId, out var channel))
            {
                channel.Writer.TryComplete();
            }

            if (_activeCompletions.TryRemove(sessionId, out var tcs))
            {
                tcs.TrySetResult();
            }
        });

        connection.On<int>("ReceiveQueuePosition", position =>
        {
            QueuePositionReceived?.Invoke(position);
        });

        connection.On<string, string, string>("ReceiveLog", (level, category, message) =>
        {
            LogReceived?.Invoke(level, category, message);
        });

        connection.On<InferenceMetrics, object>("ReceiveMetrics", (metrics, _) =>
        {
            _onMetricsCallback?.Invoke(metrics);
        });

        connection.On<DownloadProgress>("ReceiveDownloadProgress", progress =>
        {
            _onDownloadProgressCallback?.Invoke(progress);
            DownloadProgressReceived?.Invoke(progress);
        });

        connection.On<GatewayStatusDetails>("ReceiveGatewayStatus", status =>
        {
            GatewayStatusReceived?.Invoke(status);
        });
    }

    #region Data Plane & Inference

    private async Task EnsureConnectedAsync(CancellationToken ct)
    {
        while (_hubConnection != null && _hubConnection.State == HubConnectionState.Reconnecting)
        {
            await Task.Delay(200, ct);
        }

        if (_hubConnection != null && _hubConnection.State == HubConnectionState.Connected)
        {
            return;
        }

        await _connectionLock.WaitAsync(ct);
        try
        {
            while (_hubConnection != null && _hubConnection.State == HubConnectionState.Reconnecting)
            {
                await Task.Delay(200, ct);
            }

            if (_hubConnection != null && _hubConnection.State == HubConnectionState.Connected)
            {
                return;
            }

            if (_hubConnection != null)
            {
                await _hubConnection.DisposeAsync();
            }

            _joinedSessions.Clear();
            _hubConnection = new HubConnectionBuilder()
                .WithUrl(_hubUrl, options =>
                {
                    if (!string.IsNullOrWhiteSpace(_apiKey))
                    {
                        options.AccessTokenProvider = () => Task.FromResult(_apiKey)!;
                    }
                })
                .WithAutomaticReconnect()
                .Build();

            RegisterHubEventHandlers(_hubConnection);
            await _hubConnection.StartAsync(ct);
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public Task PurgeIdleContextsAsync(string repoId, CancellationToken ct = default)
    {
        if (_hubConnection == null)
        {
            throw new InvalidOperationException("Cannot purge VRAM: not connected to Remote Gateway.");
        }

        return _hubConnection.InvokeAsync("PurgeIdleContextsAsync", repoId, ct);
    }

    public Task DestroySessionAsync(string sessionId, CancellationToken ct = default)
    {
        if (_hubConnection == null)
        {
            throw new InvalidOperationException("Cannot destroy session: not connected to Remote Gateway.");
        }

        return _hubConnection.InvokeAsync("DestroySession", sessionId, ct);
    }

    public async IAsyncEnumerable<string> StreamChatAsync(
        string sessionId, string repoId, ChatMessage deltaMessage, [EnumeratorCancellation] CancellationToken ct)
    {
        var outputChannel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = true
        });

        _ = Task.Run(() => ExecuteStreamingPipelineAsync(sessionId, repoId, deltaMessage, outputChannel.Writer, ct), CancellationToken.None);

        await foreach (var token in outputChannel.Reader.ReadAllAsync(ct))
        {
            yield return token;
        }
    }

    private async Task ExecuteStreamingPipelineAsync(
        string sessionId, string repoId, ChatMessage deltaMessage, ChannelWriter<string> outputWriter, CancellationToken ct)
    {
        const int maxAttempts = 2;
        Exception? terminalException = null;

        try
        {
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                await EnsureConnectedAsync(ct);
                var connection = _hubConnection ?? throw new InvalidOperationException("SignalR Hub connection is not established.");

                var internalChannel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
                {
                    SingleReader = true,
                    SingleWriter = true
                });

                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _activeChannels[sessionId] = internalChannel;
                _activeCompletions[sessionId] = tcs;

                bool retryNeeded = false;
                bool yieldedAny = false;
                bool promptDispatched = false;
                int cancelSent = 0;

                Task NotifyCancelOnceAsync()
                {
                    if (Interlocked.Exchange(ref cancelSent, 1) == 0)
                    {
                        return TryCancelGenerationOnHubAsync(connection, sessionId);
                    }

                    return Task.CompletedTask;
                }

                try
                {
                    if (!_joinedSessions.ContainsKey(sessionId))
                    {
                        await connection.InvokeAsync("JoinSession", sessionId, repoId ?? string.Empty, ct);
                        _joinedSessions.TryAdd(sessionId, true);
                    }

                    await connection.SendAsync("SendPromptDelta", sessionId, deltaMessage, ct);
                    promptDispatched = true;

                    using var cancelRegistration = ct.Register(() => _ = NotifyCancelOnceAsync());

                    await foreach (var token in internalChannel.Reader.ReadAllAsync(ct))
                    {
                        yieldedAny = true;
                        await outputWriter.WriteAsync(token, ct);
                    }

                    await tcs.Task.WaitAsync(ct);
                    return;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    if (promptDispatched)
                    {
                        await NotifyCancelOnceAsync();
                    }

                    throw;
                }
                catch (GatewayOperationException ex) when (!yieldedAny && attempt < maxAttempts && ex.ErrorCode == GatewayErrorCode.SessionNotFound)
                {
                    _joinedSessions.TryRemove(sessionId, out _);
                    retryNeeded = true;
                }
                finally
                {
                    _activeChannels.TryRemove(sessionId, out _);
                    _activeCompletions.TryRemove(sessionId, out _);
                }

                if (retryNeeded)
                {
                    await Task.Delay(300, ct);
                    continue;
                }
            }
        }
        catch (Exception ex)
        {
            terminalException = ex;
        }
        finally
        {
            outputWriter.TryComplete(terminalException);
        }
    }

    private static async Task TryCancelGenerationOnHubAsync(HubConnection connection, string sessionId)
    {
        if (connection.State != HubConnectionState.Connected)
        {
            return;
        }

        try
        {
            using var timeoutCts = new CancellationTokenSource(CancelNotificationTimeout);
            await connection.InvokeAsync("CancelGeneration", sessionId, timeoutCts.Token);
        }
        catch
        {
        }
    }

    public async Task EndSessionAsync(string sessionId, CancellationToken ct = default)
    {
        if (_hubConnection != null && _hubConnection.State == HubConnectionState.Connected)
        {
            try
            {
                await _hubConnection.InvokeAsync("LeaveSession", sessionId, ct);
            }
            catch (Exception)
            {
            }
        }
    }

    public async Task<int> GetSessionTokenCountAsync(string sessionId, CancellationToken ct = default)
    {
        await EnsureConnectedAsync(ct);
        return await _hubConnection!.InvokeAsync<int>("GetSessionTokenCount", sessionId, ct);
    }

    public async Task RollbackSessionAsync(string sessionId, int targetPosition, CancellationToken ct = default)
    {
        await EnsureConnectedAsync(ct);
        await _hubConnection!.InvokeAsync("RollbackSession", sessionId, targetPosition, ct);
    }

    public async Task ShiftSessionMemoryAsync(string sessionId, int startPos, int count, CancellationToken ct = default)
    {
        await EnsureConnectedAsync(ct);
        await _hubConnection!.InvokeAsync("ShiftSessionCache", sessionId, startPos, count, ct);
    }

    #endregion

    #region Control Plane & Model Management

    public async Task<GatewayStatusDetails> GetGatewayStatusAsync(CancellationToken ct = default)
    {
        await EnsureConnectedAsync(ct);
        return await _hubConnection!.InvokeAsync<GatewayStatusDetails>("GetGatewayStatus", ct);
    }

    public async Task<NativeModelDetails> GetActiveModelDetailsAsync(CancellationToken ct = default)
    {
        await EnsureConnectedAsync(ct);
        return await _hubConnection!.InvokeAsync<NativeModelDetails>("GetActiveModelDetailsAsync", ct);
    }

    public async Task<IReadOnlyList<NativeModelDetails>> GetLoadedModelsDetailsAsync(CancellationToken ct = default)
    {
        await EnsureConnectedAsync(ct);
        var details = await _hubConnection!.InvokeAsync<IEnumerable<NativeModelDetails>>("GetLoadedModelsDetailsAsync", ct);
        return details != null ? new List<NativeModelDetails>(details) : Array.Empty<NativeModelDetails>();
    }

    public async Task LoadModelAsync(string repoId, string? profile = null, CancellationToken ct = default)
    {
        await EnsureConnectedAsync(ct);
        await _hubConnection!.InvokeAsync("LoadModelAsync", repoId, profile, ct);
    }

    public async Task UnloadModelAsync(string repoId, CancellationToken ct = default)
    {
        await EnsureConnectedAsync(ct);
        await _hubConnection!.InvokeAsync("UnloadModelAsync", repoId, ct);
    }

    public async Task SwapModelAsync(string repoId, string? profile = null, CancellationToken ct = default)
    {
        await EnsureConnectedAsync(ct);
        await _hubConnection!.InvokeAsync("SwapModelAsync", repoId, profile, ct);
    }

    public async Task DownloadModelAsync(string repoId, CancellationToken ct = default)
    {
        await EnsureConnectedAsync(ct);
        await _hubConnection!.InvokeAsync("DownloadModelAsync", repoId, ct);
    }

    public async Task SubscribeToModelDownloadAsync(string repoId, CancellationToken ct = default)
    {
        await EnsureConnectedAsync(ct);
        await _hubConnection!.InvokeAsync("SubscribeToModelDownload", repoId, ct);
    }

    public async Task UnsubscribeFromModelDownloadAsync(string repoId, CancellationToken ct = default)
    {
        await EnsureConnectedAsync(ct);
        await _hubConnection!.InvokeAsync("UnsubscribeFromModelDownload", repoId, ct);
    }

    #endregion

    #region Observability & Telemetry

    public async Task ConnectTelemetryAsync(
        Action<InferenceMetrics> onMetrics, Action<DownloadProgress> onSsrProgress, CancellationToken ct)
    {
        _onMetricsCallback = onMetrics;
        _onDownloadProgressCallback = onSsrProgress;
        await EnsureConnectedAsync(ct);
    }

    #endregion

    public async Task<EmbeddingResponse> GenerateEmbeddingsAsync(string repoId, EmbeddingRequest request, CancellationToken ct = default)
    {
        await EnsureConnectedAsync(ct);
        return await _hubConnection!.InvokeAsync<EmbeddingResponse>("GenerateEmbeddingsAsync", repoId, request, ct);
    }

    public async Task<int> GetEmbeddingDimensionAsync(string repoId, CancellationToken ct = default)
    {
        await EnsureConnectedAsync(ct);
        return await _hubConnection!.InvokeAsync<int>("GetEmbeddingDimensionAsync", repoId, ct);
    }

    public async ValueTask DisposeAsync()
    {
        _connectionLock.Dispose();
        if (_hubConnection != null)
        {
            await _hubConnection.DisposeAsync();
            _hubConnection = null;
        }
    }
}
