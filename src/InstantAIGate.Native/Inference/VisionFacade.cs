namespace InstantAIGate.Native.Inference;

using InstantAIGate.Core.Dtos.Config;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Interfaces.Inference;
using InstantAIGate.Core.Interfaces.Native;
using InstantAIGate.Native.Bindings;
using InstantAIGate.Native.Handles;
using System;

public class VisionFacade : IVisionFacade
{
    public VisionContext InitializeContext(string projectorPath, IModelHandle modelHandle) =>
        InitializeContext(projectorPath, modelHandle, settings: null);

    public VisionContext InitializeContext(string projectorPath, IModelHandle modelHandle, ModelSettings? settings)
    {
        if (string.IsNullOrWhiteSpace(projectorPath))
            throw new ArgumentException("Projector path is required.", nameof(projectorPath));
        if (modelHandle is not LlamaModelHandle nativeHandle)
            throw new ArgumentException("Invalid model handle type.", nameof(modelHandle));

        var ctxParams = MtmdNative.mtmd_context_params_default();
        if (settings is not null)
        {
            ctxParams.UseGpu = settings.GpuLayerCount > 0;
            if (settings.Threads > 0)
            {
                ctxParams.NThreads = settings.Threads;
            }

            bool isQuantizedKv = !string.IsNullOrWhiteSpace(settings.KvCacheQuantization)
                && !string.Equals(settings.KvCacheQuantization, "F16", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(settings.KvCacheQuantization, "F32", StringComparison.OrdinalIgnoreCase);

            if (settings.FlashAttention || isQuantizedKv)
            {
                ctxParams.FlashAttnType = LlamaFlashAttnType.Enabled;
            }
        }

        IntPtr visionCtxPtr = MtmdNative.mtmd_init_from_file(projectorPath, nativeHandle.Pointer, in ctxParams);
        if (visionCtxPtr == IntPtr.Zero)
            throw new InvalidOperationException($"Failed to initialize vision context from '{projectorPath}'.");

        var visionHandle = new MtmdVisionHandle(visionCtxPtr);
        return new VisionContext(visionHandle, handle =>
        {
            if (handle is MtmdVisionHandle vh && vh.Pointer != IntPtr.Zero)
                MtmdNative.mtmd_free(vh.Pointer);
        });
    }
}