namespace InstantAIGate.Core.Interfaces.Inference;

using InstantAIGate.Core.Dtos.Config;
using InstantAIGate.Core.Dtos.Inference;
using InstantAIGate.Core.Interfaces.Native;

public interface IVisionFacade
{
    VisionContext InitializeContext(string projectorPath, IModelHandle modelHandle);

    /// <summary>
    /// Initializes the multimodal vision projector context aligned with the active model's
    /// hardware profile (<see cref="ModelSettings.FlashAttention"/>, <see cref="ModelSettings.GpuLayerCount"/>,
    /// and <see cref="ModelSettings.Threads"/>). Default implementation delegates to the legacy
    /// overload to keep existing mocks and tests source-compatible.
    /// </summary>
    VisionContext InitializeContext(string projectorPath, IModelHandle modelHandle, ModelSettings? settings) =>
        InitializeContext(projectorPath, modelHandle);
}