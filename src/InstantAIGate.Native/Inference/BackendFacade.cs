namespace InstantAIGate.Native.Inference;

using InstantAIGate.Core.Dtos.Config;
using InstantAIGate.Core.Dtos.Inference.Native;
using InstantAIGate.Core.Interfaces.Inference;
using InstantAIGate.Core.Interfaces.Native;
using InstantAIGate.Native.Bindings;
using InstantAIGate.Native.Handles;
using System;
using System.Runtime.InteropServices;
using BackendLogCallback = InstantAIGate.Core.Interfaces.Inference.BackendLogCallback;

public class BackendFacade : IBackendFacade
{
    private static GgmlLogCallback? _nativeLogCallback;

    public void LoadAllBackends() => LlamaNative.llama_backend_init();

    public void BackendInit() => LlamaNative.llama_backend_init();

    public void BackendFree() => LlamaNative.llama_backend_free();

    public bool SupportsGpuOffload() => LlamaNative.llama_supports_gpu_offload();

    public IModelHandle LoadModel(ModelSettings settings, string modelPath)
    {
        var modelParams = LlamaNative.llama_model_default_params();
        modelParams.NGpuLayers = settings.GpuLayerCount;
        modelParams.MainGpu = settings.MainGPU;
        modelParams.LoadMode = settings.UseMemoryLock
            ? LlamaLoadMode.MMapMLock
            : LlamaLoadMode.MMap;
        modelParams.SplitMode = settings.GpuLayerCount > 0
            ? LlamaSplitMode.Layer
            : LlamaSplitMode.None;

        IntPtr ptr = LlamaNative.llama_model_load_from_file(modelPath, in modelParams, (nuint)modelPath.Length);
        return ptr != IntPtr.Zero
            ? new LlamaModelHandle(ptr)
            : throw new InvalidOperationException("Failed to load model natively.");
    }

    public int GetEmbeddingDimension(IModelHandle modelHandle)
    {
        if (modelHandle is not LlamaModelHandle nativeHandle || nativeHandle.Pointer == IntPtr.Zero)
            throw new ArgumentException("Invalid model handle type.", nameof(modelHandle));

        int dimension = LlamaNative.llama_model_n_embd(nativeHandle.Pointer);
        if (dimension <= 0)
            throw new InvalidOperationException("Native engine returned non-positive embedding dimension.");

        return dimension;
    }

    public bool CanShiftContextMemory(IContextHandle contextHandle)
    {
        if (contextHandle is not LlamaContextHandle nativeHandle || nativeHandle.Pointer == IntPtr.Zero)
            return false;

        IntPtr mem = LlamaNative.llama_get_memory(nativeHandle.Pointer);
        return mem != IntPtr.Zero && LlamaNative.llama_memory_can_shift(mem);
    }

    public bool RemoveContextMemoryRange(IContextHandle contextHandle, int seqId, int p0, int p1)
    {
        if (contextHandle is not LlamaContextHandle nativeHandle || nativeHandle.Pointer == IntPtr.Zero)
            return false;

        IntPtr mem = LlamaNative.llama_get_memory(nativeHandle.Pointer);
        return mem != IntPtr.Zero && LlamaNative.llama_memory_seq_rm(mem, seqId, p0, p1);
    }

    public void ShiftContextMemoryRange(IContextHandle contextHandle, int seqId, int p0, int p1, int delta)
    {
        if (contextHandle is not LlamaContextHandle nativeHandle || nativeHandle.Pointer == IntPtr.Zero)
            return;

        IntPtr mem = LlamaNative.llama_get_memory(nativeHandle.Pointer);
        if (mem != IntPtr.Zero)
        {
            LlamaNative.llama_memory_seq_add(mem, seqId, p0, p1, delta);
        }
    }

    public IContextHandle CreateContext(IModelHandle modelHandle, ModelSettings settings)
    {
        if (modelHandle is not LlamaModelHandle nativeHandle)
            throw new ArgumentException("Invalid model handle type.", nameof(modelHandle));

        var ctxParams = LlamaNative.llama_context_default_params();
        ctxParams.NCtx = settings.ContextSize > 0 ? (uint)settings.ContextSize : 2048;
        ctxParams.NBatch = settings.BatchSize > 0 ? (uint)settings.BatchSize : 512;
        // WHY CLAMP UBATCH: llama_init_from_model rejects configurations where physical ubatch exceeds logical batch.
        if (ctxParams.NUbatch == 0 || ctxParams.NUbatch > ctxParams.NBatch)
        {
            ctxParams.NUbatch = ctxParams.NBatch;
        }
        ctxParams.NThreads = settings.Threads > 0 ? settings.Threads : Environment.ProcessorCount;
        ctxParams.NThreadsBatch = ctxParams.NThreads;
        ctxParams.Embeddings = settings.Embeddings;
        ctxParams.OffloadKqv = settings.GpuLayerCount > 0;
        ctxParams.FlashAttnType = settings.FlashAttention ? LlamaFlashAttnType.Enabled : LlamaFlashAttnType.Disabled;
        ctxParams.NoPerf = false;

        var ggmlType = settings.KvCacheQuantization?.ToUpperInvariant() switch
        {
            "Q8_0" or "Q8_K" => GgmlType.Q8_0,
            "Q4_K" => GgmlType.Q4_K,
            "Q5_K" => GgmlType.Q5_K,
            "F32" => GgmlType.F32,
            "Q4_0" => GgmlType.Q4_0,
            _ => GgmlType.F16
        };
        ctxParams.TypeK = ggmlType;
        ctxParams.TypeV = ggmlType;

        IntPtr ptr = LlamaNative.llama_init_from_model(nativeHandle.Pointer, in ctxParams);
        return ptr != IntPtr.Zero
            ? new LlamaContextHandle(ptr)
            : throw new InvalidOperationException("Failed to create context natively.");
    }

    public void FreeModel(IModelHandle modelHandle)
    {
        if (modelHandle is LlamaModelHandle nativeHandle && nativeHandle.Pointer != IntPtr.Zero)
            LlamaNative.llama_model_free(nativeHandle.Pointer);
    }

    public void FreeContext(IContextHandle contextHandle)
    {
        if (contextHandle is LlamaContextHandle nativeHandle && nativeHandle.Pointer != IntPtr.Zero)
            LlamaNative.llama_free(nativeHandle.Pointer);
    }

    public void ClearContextMemory(IContextHandle contextHandle, bool clearKvCache)
    {
        if (contextHandle is LlamaContextHandle nativeHandle && nativeHandle.Pointer != IntPtr.Zero)
        {
            IntPtr memPtr = LlamaNative.llama_get_memory(nativeHandle.Pointer);
            if (memPtr != IntPtr.Zero)
            {
                LlamaNative.llama_memory_clear(memPtr, clearKvCache);
            }
        }
    }

    public int GetModelLayerCount(IModelHandle modelHandle)
    {
        if (modelHandle is LlamaModelHandle nativeHandle && nativeHandle.Pointer != IntPtr.Zero)
        {
            return LlamaNative.llama_model_n_layer(nativeHandle.Pointer);
        }
        return 0;
    }

    public float[]? GetEmbeddings(IContextHandle contextHandle, int seqId)
    {
        if (contextHandle is not LlamaContextHandle nativeHandle || nativeHandle.Pointer == IntPtr.Zero)
            return null;

        IntPtr embeddingsPtr = LlamaNative.llama_get_embeddings_seq(nativeHandle.Pointer, seqId);
        if (embeddingsPtr == IntPtr.Zero)
            return null;

        IntPtr modelPtr = LlamaNative.llama_get_model(nativeHandle.Pointer);
        int embeddingDim = LlamaNative.llama_model_n_embd(modelPtr);
        if (embeddingDim <= 0)
            return null;

        float[] embeddings = new float[embeddingDim];
        Marshal.Copy(embeddingsPtr, embeddings, 0, embeddingDim);
        return embeddings;
    }

    public long GetSequenceStateSize(IContextHandle contextHandle, int seqId)
    {
        if (contextHandle is not LlamaContextHandle nativeHandle || nativeHandle.Pointer == IntPtr.Zero)
        {
            return 0L;
        }

        nuint size = LlamaNative.llama_state_seq_get_size(nativeHandle.Pointer, seqId);
        return size <= long.MaxValue ? (long)size : long.MaxValue;
    }

    public byte[]? ExportSequenceState(IContextHandle contextHandle, int seqId, long maxBytes)
    {
        if (contextHandle is not LlamaContextHandle nativeHandle
            || nativeHandle.Pointer == IntPtr.Zero
            || maxBytes <= 0)
        {
            return null;
        }

        nuint requiredSize = LlamaNative.llama_state_seq_get_size(nativeHandle.Pointer, seqId);
        if (requiredSize == 0
            || requiredSize > (nuint)maxBytes
            || requiredSize > (nuint)int.MaxValue)
        {
            return null;
        }

        byte[] buffer = new byte[(int)requiredSize];
        nuint written = LlamaNative.llama_state_seq_get_data(
            nativeHandle.Pointer,
            buffer,
            requiredSize,
            seqId);

        if (written == 0)
        {
            return null;
        }

        if (written < requiredSize)
        {
            Array.Resize(ref buffer, (int)written);
        }

        return buffer;
    }

    public bool ImportSequenceState(IContextHandle contextHandle, int seqId, byte[] stateData)
    {
        if (contextHandle is not LlamaContextHandle nativeHandle
            || nativeHandle.Pointer == IntPtr.Zero
            || stateData is null
            || stateData.Length == 0)
        {
            return false;
        }

        IntPtr mem = LlamaNative.llama_get_memory(nativeHandle.Pointer);
        if (mem != IntPtr.Zero)
        {
            LlamaNative.llama_memory_seq_rm(mem, seqId, -1, -1);
        }

        nuint read = LlamaNative.llama_state_seq_set_data(
            nativeHandle.Pointer,
            stateData,
            (nuint)stateData.Length,
            seqId);

        return read > 0;
    }

    public void SetLogCallback(BackendLogCallback callback)
    {
        _nativeLogCallback = (level, text, _) =>
        {
            if (text == IntPtr.Zero) return;
            try
            {
                int coreLevel = level switch
                {
                    GgmlLogLevel.Error => 3,
                    GgmlLogLevel.Warn => 2,
                    GgmlLogLevel.Debug => 4,
                    _ => 1
                };
                string message = Marshal.PtrToStringUTF8(text) ?? string.Empty;
                callback.Invoke(coreLevel, message);
            }
            catch
            {
            }
        };
        LlamaNative.llama_log_set(_nativeLogCallback, IntPtr.Zero);
    }

    public ulong GetModelSizeBytes(IModelHandle modelHandle)
    {
        if (modelHandle is not LlamaModelHandle nativeHandle || nativeHandle.Pointer == IntPtr.Zero)
        {
            return 0;
        }
        return LlamaNative.llama_model_size(nativeHandle.Pointer);
    }

    public ContextPerformanceData GetContextPerformance(IContextHandle contextHandle)
    {
        if (contextHandle is not LlamaContextHandle nativeHandle || nativeHandle.Pointer == IntPtr.Zero)
        {
            return new ContextPerformanceData(
                PromptMs: 0.0,
                EvalMs: 0.0,
                SampleMs: 0.0,
                PromptTokens: 0,
                EvalTokens: 0,
                SampleCount: 0);
        }

        LlamaPerfContextData perf = LlamaNative.llama_perf_context(nativeHandle.Pointer);
        return new ContextPerformanceData(
            PromptMs: perf.TPromptMs,
            EvalMs: perf.TEvalMs,
            SampleMs: 0.0,
            PromptTokens: perf.NPrompt,
            EvalTokens: perf.NEval,
            SampleCount: perf.NEval);
    }

    public void ResetContextPerformance(IContextHandle contextHandle)
    {
        if (contextHandle is not LlamaContextHandle nativeHandle || nativeHandle.Pointer == IntPtr.Zero)
        {
            return;
        }
        LlamaNative.llama_perf_context_reset(nativeHandle.Pointer);
    }
}