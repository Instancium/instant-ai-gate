namespace InstantAIGate.Client.Chat;

using System;

/// <summary>
/// Opt-in accessors for per-turn diagnostics without widening the minimal <see cref="IChatClient"/>
/// contract.
/// WHY AN EXTENSION WITH A CAPABILITY CHECK: consumers that need FinishReason or cached token
/// accounting opt in explicitly at the call site; clients whose implementation lacks the diagnostics
/// surface fail fast with a clear contract violation instead of silently degrading to buffered text.
/// </summary>
public static class ChatDiagnosticsClientExtensions
{
    /// <summary>
    /// Exposes the diagnostics surface of a chat client when the underlying implementation supports it.
    /// </summary>
    /// <param name="client">The chat client instance.</param>
    /// <returns>The same instance typed as <see cref="IChatDiagnosticsClient"/>.</returns>
    /// <exception cref="NotSupportedException">
    /// Thrown when the implementation does not provide per-turn diagnostics.
    /// </exception>
    public static IChatDiagnosticsClient AsDiagnostics(this IChatClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (client is IChatDiagnosticsClient diagnostics)
        {
            return diagnostics;
        }

        throw new NotSupportedException(
            $"The underlying chat client '{client.GetType().FullName}' does not implement " +
            $"{nameof(IChatDiagnosticsClient)}. Use a diagnostics-capable factory or strategy client.");
    }

    /// <summary>
    /// Determines whether a chat client exposes the per-turn diagnostics surface.
    /// </summary>
    /// <param name="client">The chat client instance.</param>
    /// <returns><c>true</c> when <see cref="AsDiagnostics"/> will succeed.</returns>
    public static bool SupportsDiagnostics(this IChatClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client is IChatDiagnosticsClient;
    }
}
