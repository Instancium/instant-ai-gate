namespace InstantAIGate.Core.Services.Inference;

using InstantAIGate.Core.Dtos.Config;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Dtos.Session;
using InstantAIGate.Core.Dtos.Status;
using InstantAIGate.Core.Exceptions;
using InstantAIGate.Core.Interfaces.Inference;
using InstantAIGate.Core.Interfaces.Infrastructure;
using InstantAIGate.Core.Interfaces.Native;
using InstantAIGate.Core.Services.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

public class ModelProvider : IModelProvider, IDisposable
{
    private const int MaxRecentNativeDiagnostics = 8;

    private readonly ILogger<ModelProvider> _logger;
    private readonly IBackendFacade _backendFacade;
    private readonly IVisionFacade _visionFacade;
    private readonly IHardwareTelemetryProvider? _hardwareTelemetryProvider;
    private readonly ResourceGuardSettings _resourceGuardSettings;

    // RULE OF OPAQUE HANDLES: IntPtr replaced with Marker Interfaces.
    // OrdinalIgnoreCase aligns lookup semantics with ModelManager across all repoId keys.
    private readonly ConcurrentDictionary<string, IModelHandle> _modelCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, VisionContext> _visionCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ModelSettings> _configCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ConcurrentBag<IContextHandle>> _pools = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _initLocks = new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentQueue<string> _recentNativeDiagnostics = new();
    private static bool _isBackendInitialized;
    private static readonly object _backendLock = new();
    private static BackendLogCallback? _logCallback;
    private static ILogger<ModelProvider>? _staticLogger;
    private static bool _isStderrRedirected;
    private static readonly object _stderrLock = new();

    public ModelProvider(
        ILogger<ModelProvider> logger,
        IBackendFacade backendFacade,
        IVisionFacade visionFacade,
        IHardwareTelemetryProvider? hardwareTelemetryProvider = null,
        IOptions<ResourceGuardSettings>? resourceGuardOptions = null)
    {
        _logger = logger;
        _backendFacade = backendFacade;
        _visionFacade = visionFacade;
        _hardwareTelemetryProvider = hardwareTelemetryProvider;
        _resourceGuardSettings = resourceGuardOptions?.Value ?? new ResourceGuardSettings();
        _staticLogger = logger;
        RedirectStderr();
    }

    #region Logging & Bootstrapping

    private void RedirectStderr()
    {
        lock (_stderrLock)
        {
            if (_isStderrRedirected) return;
            try
            {
                Console.SetError(new LlamaStderrLogger(_logger));
                _isStderrRedirected = true;
            }
            catch (Exception ex)
            {
                _staticLogger?.LogWarning(ex, "Failed to redirect standard error stream.");
            }
        }
    }

    private void SetupLlamaLogging()
    {
        if (_logCallback == null)
        {
            _logCallback = LlamaLogHandler;
            _backendFacade.SetLogCallback(_logCallback);
        }
    }

    private static void LlamaLogHandler(int level, string message)
    {
        if (string.IsNullOrWhiteSpace(message) || _staticLogger == null) return;
        string cleanMessage = message.TrimEnd('\n', '\r');
        if (string.IsNullOrWhiteSpace(cleanMessage)) return;

        if (level is 2 or 3)
        {
            RecordNativeDiagnostic(cleanMessage);
        }

        try
        {
            switch (level)
            {
                case 3: _staticLogger.LogError("[Native] {Message}", cleanMessage); break;
                case 2: _staticLogger.LogWarning("[Native] {Message}", cleanMessage); break;
                case 4: _staticLogger.LogDebug("[Native] {Message}", cleanMessage); break;
                default: _staticLogger.LogInformation("[Native] {Message}", cleanMessage); break;
            }
        }
        catch
        {
            // STRICT P/INVOKE RULE:
            // Never allow exceptions (e.g., ObjectDisposedException
            // from disposed loggers between tests) to propagate back into unmanaged C++ code.
            // Doing so instantly kills the testhost.exe process (Fatal Execution Engine Error).
        }
    }

    private static void RecordNativeDiagnostic(string line)
    {
        _recentNativeDiagnostics.Enqueue(line);
        while (_recentNativeDiagnostics.Count > MaxRecentNativeDiagnostics
            && _recentNativeDiagnostics.TryDequeue(out _))
        {
        }
    }

    private static string? GetRecentNativeDiagnosticSummary()
    {
        string[] snapshot = _recentNativeDiagnostics.ToArray();
        if (snapshot.Length == 0)
        {
            return null;
        }

        int start = Math.Max(0, snapshot.Length - 3);
        return string.Join(" | ", snapshot[start..]);
    }

    private class LlamaStderrLogger : TextWriter
    {
        private readonly ILogger _logger;
        private readonly StringBuilder _buffer = new();

        public LlamaStderrLogger(ILogger logger) => _logger = logger;

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            _buffer.Append(value);
            if (value == '\n') FlushLine();
        }

        public override void Write(string? value)
        {
            if (value is null) return;
            _buffer.Append(value);
            if (value.Contains('\n')) FlushLine();
        }

        private void FlushLine()
        {
            string line = _buffer.ToString().TrimEnd('\n', '\r');
            _buffer.Clear();
            if (!string.IsNullOrWhiteSpace(line))
            {
                RecordNativeDiagnostic(line);
                _logger.LogWarning("[llama.cpp STDERR] {Message}", line);
            }
        }
    }

    #endregion

    public bool IsLoaded(string repoId) => _modelCache.ContainsKey(repoId);

    public async Task InitializeAsync(ModelSettings config, ResolvedModelPaths resolvedPaths, CancellationToken ct = default)
    {
        if (config == null || string.IsNullOrWhiteSpace(config.RepoId))
            throw new ArgumentException("Config and RepoId required.", nameof(config));

        var repoId = config.RepoId;
        var initLock = _initLocks.GetOrAdd(repoId, _ => new SemaphoreSlim(1, 1));
        await initLock.WaitAsync(ct);
        try
        {
            if (_modelCache.ContainsKey(repoId)) return;

            lock (_backendLock)
            {
                if (!_isBackendInitialized)
                {
                    _logger.LogInformation("Initializing backends via Facade...");
                    SetupLlamaLogging();
                    _backendFacade.LoadAllBackends();
                    _backendFacade.BackendInit();
                    _isBackendInitialized = true;
                }
            }

            _logger.LogInformation("Delegating Model Load to Native Facade for '{RepoId}'...", repoId);
            IModelHandle modelHandle = _backendFacade.LoadModel(config, resolvedPaths.PrimaryModelPath);
            if (modelHandle == null)
                throw new InvalidOperationException($"Native engine returned null handle for '{repoId}'.");

            if (_modelCache.TryAdd(repoId, modelHandle))
            {
                _configCache.TryAdd(repoId, config);
                _logger.LogInformation("Model '{RepoId}' loaded successfully.", repoId);

                if (config.VisionSupport && !string.IsNullOrEmpty(resolvedPaths.VisionProjectorPath))
                {
                    var visionContext = _visionFacade.InitializeContext(resolvedPaths.VisionProjectorPath, modelHandle, config);
                    _visionCache.TryAdd(repoId, visionContext);
                }

                LogVramHeadroomWarningIfNeeded(repoId, config);
            }
            else
            {
                _backendFacade.FreeModel(modelHandle);
            }
        }
        finally
        {
            initLock.Release();
        }
    }

    public async Task<InferenceContext> GetInferenceContextAsync(string repoId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repoId))
            throw new ArgumentException("RepoId required.", nameof(repoId));

        ModelContext textContext;
        if (_pools.TryGetValue(repoId, out var pool) && pool.TryTake(out IContextHandle? ctxHandle))
        {
            _backendFacade.ClearContextMemory(ctxHandle, true);
            textContext = new ModelContext(ctxHandle, (ptr, suppress) => ReturnContextToPool(repoId, ptr, suppress));
        }
        else
        {
            var initLock = _initLocks.GetOrAdd(repoId, _ => new SemaphoreSlim(1, 1));
            await initLock.WaitAsync(ct);
            try
            {
                if (_pools.TryGetValue(repoId, out pool) && pool.TryTake(out ctxHandle))
                {
                    _backendFacade.ClearContextMemory(ctxHandle, true);
                    textContext = new ModelContext(ctxHandle, (ptr, suppress) => ReturnContextToPool(repoId, ptr, suppress));
                }
                else if (_modelCache.TryGetValue(repoId, out IModelHandle? modelHandle) && _configCache.TryGetValue(repoId, out var config))
                {
                    IContextHandle newCtxHandle = CreateContextWithIdleReclaim(repoId, modelHandle, config);
                    textContext = new ModelContext(newCtxHandle, (ptr, suppress) => ReturnContextToPool(repoId, ptr, suppress));
                }
                else
                {
                    throw new InvalidOperationException($"Model '{repoId}' not loaded.");
                }
            }
            finally
            {
                initLock.Release();
            }
        }

        _visionCache.TryGetValue(repoId, out var masterVisionContext);
        VisionContext? requestVisionContext = masterVisionContext != null
            ? new VisionContext(masterVisionContext.Handle, _ => { })
            : null;

        return new InferenceContext(textContext, requestVisionContext);
    }

    private IContextHandle CreateContextWithIdleReclaim(
        string repoId,
        IModelHandle modelHandle,
        ModelSettings config)
    {
        Exception? firstFailure = null;
        try
        {
            IContextHandle? handle = _backendFacade.CreateContext(modelHandle, config);
            if (handle is not null)
            {
                LogVramHeadroomWarningIfNeeded(repoId, config);
                return handle;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or SEHException)
        {
            firstFailure = ex;
        }

        // WHY RECLAIM IDLE POOLS ONLY: freeing unused idle contexts across loaded models
        // (for example, an idle embedding context sitting in VRAM) reclaims memory without
        // mutating any active session or altering configured ContextSize.
        int purged = PurgeAllIdleContexts();
        if (purged > 0)
        {
            _logger.LogWarning(
                firstFailure,
                "Initial native context allocation for '{RepoId}' (ContextSize={ContextSize}) failed; " +
                "purged {PurgedCount} idle pooled context(s) and retrying once.",
                repoId, config.ContextSize, purged);
            try
            {
                IContextHandle? retryHandle = _backendFacade.CreateContext(modelHandle, config);
                if (retryHandle is not null)
                {
                    LogVramHeadroomWarningIfNeeded(repoId, config);
                    return retryHandle;
                }
            }
            catch (Exception retryEx) when (retryEx is InvalidOperationException or SEHException)
            {
                firstFailure = retryEx;
            }
        }

        HardwareMetricsDto? hw = CaptureHardwareSafely();
        string vramDiag = ResourceHeadroomEvaluator.FormatVramDiagnostic(hw);
        string? nativeDiag = GetRecentNativeDiagnosticSummary();
        string nativeSuffix = string.IsNullOrWhiteSpace(nativeDiag)
            ? string.Empty
            : $" Native detail: {nativeDiag}.";

        string message =
            $"Insufficient VRAM or native memory to allocate context for '{repoId}' " +
            $"(ContextSize={config.ContextSize}, GpuLayers={config.GpuLayerCount}). {vramDiag}.{nativeSuffix} " +
            "Close idle sessions, lower ContextSize in server profile, or offload auxiliary models (such as embeddings) to CPU.";

        _logger.LogError(firstFailure, "{Message}", message);

        if (config.GpuLayerCount > 0)
        {
            throw new GatewayOperationException(
                sessionId: null,
                GatewayErrorCode.InsufficientVram,
                message,
                firstFailure);
        }

        throw new InvalidOperationException(message, firstFailure);
    }

    private void LogVramHeadroomWarningIfNeeded(string repoId, ModelSettings config)
    {
        if (config.GpuLayerCount <= 0 || _hardwareTelemetryProvider is null)
        {
            return;
        }

        HardwareMetricsDto? hw = CaptureHardwareSafely();
        if (hw is null)
        {
            return;
        }

        GatewayResourceHeadroom headroom = ResourceHeadroomEvaluator.Evaluate(hw, _resourceGuardSettings);
        if (headroom.PressureLevel is ResourcePressureLevel.Warning or ResourcePressureLevel.Critical)
        {
            _logger.LogWarning(
                "VRAM pressure after allocating '{RepoId}' (ContextSize={ContextSize}, MaxContexts={MaxContexts}): {Warning}",
                repoId,
                config.ContextSize,
                config.MaxContexts,
                headroom.WarningMessage);
        }
    }

    private HardwareMetricsDto? CaptureHardwareSafely()
    {
        try
        {
            return _hardwareTelemetryProvider?.CaptureMetrics();
        }
        catch
        {
            return null;
        }
    }

    private void ReturnContextToPool(string repoId, IContextHandle ctxHandle, bool suppressPool)
    {
        if (ctxHandle == null) return;
        try
        {
            if (suppressPool || !_modelCache.ContainsKey(repoId))
            {
                _logger.LogInformation("Context explicitly destroyed or model inactive. Releasing VRAM handle directly for '{RepoId}'.", repoId);
                try
                {
                    _backendFacade.ClearContextMemory(ctxHandle, true);
                }
                catch (Exception clearEx)
                {
                    _logger.LogDebug(clearEx, "ClearContextMemory skipped while freeing destroyed context for '{RepoId}'.", repoId);
                }
                _backendFacade.FreeContext(ctxHandle);
                return;
            }

            _backendFacade.ClearContextMemory(ctxHandle, true);
            _pools.GetOrAdd(repoId, _ => new ConcurrentBag<IContextHandle>()).Add(ctxHandle);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to pool context for '{RepoId}'. Freeing natively.", repoId);
            try
            {
                _backendFacade.FreeContext(ctxHandle);
            }
            catch (Exception freeEx)
            {
                _logger.LogDebug(freeEx, "Failed to free native context handle for '{RepoId}'.", repoId);
            }
        }
    }

    public void PurgeIdleContexts(string repoId)
    {
        if (_pools.TryGetValue(repoId, out var pool))
        {
            int purgedCount = 0;
            while (pool.TryTake(out IContextHandle? ctxHandle))
            {
                _backendFacade.ClearContextMemory(ctxHandle, true);
                _backendFacade.FreeContext(ctxHandle);
                purgedCount++;
            }
            if (purgedCount > 0)
            {
                _logger.LogInformation("Purged {Count} idle contexts for model '{RepoId}'.", purgedCount, repoId);
            }
        }
    }

    public int PurgeAllIdleContexts()
    {
        int totalPurged = 0;
        foreach (var kvp in _pools)
        {
            int purgedForModel = 0;
            while (kvp.Value.TryTake(out IContextHandle? ctxHandle))
            {
                try
                {
                    _backendFacade.ClearContextMemory(ctxHandle, true);
                }
                catch
                {
                }
                try
                {
                    _backendFacade.FreeContext(ctxHandle);
                }
                catch
                {
                }
                purgedForModel++;
            }
            if (purgedForModel > 0)
            {
                _logger.LogInformation("Purged {Count} idle contexts for model '{RepoId}'.", purgedForModel, kvp.Key);
                totalPurged += purgedForModel;
            }
        }
        return totalPurged;
    }

    public Task<ModelWeights> GetWeightsAsync(string repoId, CancellationToken ct = default)
    {
        if (!_modelCache.TryGetValue(repoId, out IModelHandle? modelHandle))
            throw new KeyNotFoundException($"Weights for '{repoId}' missing.");

        // isOwned: false ensures the caller cannot dispose the cached native model
        return Task.FromResult(new ModelWeights(modelHandle, isOwned: false, _backendFacade));
    }

    public void UnloadModel(string repoId)
    {
        if (_pools.TryRemove(repoId, out var pool))
        {
            while (pool.TryTake(out IContextHandle? ctxHandle))
            {
                _backendFacade.FreeContext(ctxHandle);
            }
        }
        if (_visionCache.TryRemove(repoId, out var visionCtx))
        {
            visionCtx.Dispose();
        }
        if (_modelCache.TryRemove(repoId, out IModelHandle? modelHandle))
        {
            _backendFacade.FreeModel(modelHandle);
        }
        _configCache.TryRemove(repoId, out _);
        _initLocks.TryRemove(repoId, out _);
        _logger.LogInformation("Model '{RepoId}' was successfully unloaded and memory cleared.", repoId);
    }

    public IEnumerable<ModelRegistryStatus> GetStatus() => _modelCache.Keys.Select(r =>
    {
        _pools.TryGetValue(r, out var p);
        _configCache.TryGetValue(r, out var c);
        return new ModelRegistryStatus(
            r, true, p?.Count ?? 0, c?.MaxContexts ?? 4, c?.GpuLayerCount ?? 0, c?.Type ?? ModelType.Audio);
    });

    public IEnumerable<NativeModelDetails> GetNativeDetails() => _modelCache.Keys.Select(r =>
    {
        _configCache.TryGetValue(r, out var c);
        _pools.TryGetValue(r, out var p);
        _modelCache.TryGetValue(r, out var modelHandle);
        int totalLayers = modelHandle != null ? _backendFacade.GetModelLayerCount(modelHandle) : 0;
        int embeddingDim = modelHandle != null ? _backendFacade.GetEmbeddingDimension(modelHandle) : 0;
        long modelWeightsBytes = modelHandle != null ? (long)_backendFacade.GetModelSizeBytes(modelHandle) : 0;

        return new NativeModelDetails
        {
            RepoId = r,
            ContextSize = c?.ContextSize ?? 2048,
            GpuLayers = c?.GpuLayerCount ?? 0,
            TotalLayers = totalLayers,
            Threads = c?.Threads ?? 4,
            FlashAttention = c?.FlashAttention ?? false,
            IdleContextsCount = p?.Count ?? 0,
            Backend = modelHandle?.BackendType ?? "llama.cpp",
            EmbeddingDimension = embeddingDim,
            IsEmbedding = c != null && (c.Embeddings || c.Type == ModelType.Embedding),
            ModelWeightsBytes = modelWeightsBytes
        };
    });

    public int GetEmbeddingDimension(string repoId)
    {
        if (string.IsNullOrWhiteSpace(repoId))
            throw new ArgumentException("RepoId required.", nameof(repoId));
        if (!_modelCache.TryGetValue(repoId, out var modelHandle))
            throw new InvalidOperationException($"Model '{repoId}' is not loaded into memory.");
        return _backendFacade.GetEmbeddingDimension(modelHandle);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        foreach (var visionCtx in _visionCache.Values) visionCtx.Dispose();
        foreach (var p in _pools.Values)
            while (p.TryTake(out IContextHandle? ctxHandle))
                _backendFacade.FreeContext(ctxHandle);
        foreach (var modelHandle in _modelCache.Values)
            _backendFacade.FreeModel(modelHandle);

        _pools.Clear();
        _modelCache.Clear();
        _visionCache.Clear();
        _initLocks.Clear();
        _configCache.Clear();

        lock (_backendLock)
        {
            if (_isBackendInitialized)
            {
                _backendFacade.BackendFree();
                _isBackendInitialized = false;
            }
        }
    }
}