namespace InstantAIGate.Client.Configuration;

using System;

/// <summary>
/// Produces isolated clones of <see cref="GatewayOptions"/> with optional per-session model
/// routing or client identifier overrides without mutating the shared singleton configuration.
/// </summary>
internal static class GatewayOptionsCloner
{
    /// <summary>
    /// Creates a validated copy of <paramref name="source"/> applying any supplied overrides.
    /// </summary>
    /// <param name="source">The base gateway options to clone.</param>
    /// <param name="llmRepoIdOverride">Optional LLM repository override, or <c>null</c> to inherit.</param>
    /// <param name="embeddingRepoIdOverride">Optional embedding repository override, or <c>null</c> to inherit.</param>
    /// <param name="clientIdOverride">Optional client identifier override, or <c>null</c> to inherit.</param>
    /// <returns>A newly constructed, validated <see cref="GatewayOptions"/> instance.</returns>
    public static GatewayOptions Clone(
        GatewayOptions source,
        string? llmRepoIdOverride = null,
        string? embeddingRepoIdOverride = null,
        string? clientIdOverride = null)
    {
        ArgumentNullException.ThrowIfNull(source);

        var clone = new GatewayOptions
        {
            BaseUrl = source.BaseUrl,
            HubPath = source.HubPath,
            AttachmentsPath = source.AttachmentsPath,
            InlineAttachmentThresholdBytes = source.InlineAttachmentThresholdBytes,
            ApiKey = source.ApiKey,
            ClientId = string.IsNullOrWhiteSpace(clientIdOverride) ? source.ClientId : clientIdOverride.Trim(),
            EmbeddingRepoId = embeddingRepoIdOverride ?? source.EmbeddingRepoId,
            LlmRepoId = llmRepoIdOverride ?? source.LlmRepoId,
            ExpectedEmbeddingDimension = source.ExpectedEmbeddingDimension,
            ContextPolicy = source.ContextPolicy,
            ReconnectDelays = source.ReconnectDelays is { Length: > 0 } ? [.. source.ReconnectDelays] : [],
            StreamCompletionGracePeriod = source.StreamCompletionGracePeriod
        };

        clone.Validate();
        return clone;
    }
}