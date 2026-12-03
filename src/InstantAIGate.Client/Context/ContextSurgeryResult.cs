namespace InstantAIGate.Client.Context;

/// <summary>
/// Verified outcome of a context surgery operation.
/// WHY VERIFIED COUNTS: TokensAfter is read back from the gateway after the mutation, not assumed,
/// so a divergence between the client ledger and the server KV-cache surfaces as an explicit
/// failure rather than silent context corruption.
/// </summary>
/// <param name="TokensBefore">Cached token count observed before the mutation.</param>
/// <param name="TokensAfter">Cached token count verified against the gateway after the mutation.</param>
/// <param name="TurnsRemoved">Number of conversation turns removed from the ledger.</param>
/// <param name="Mechanism">The physical KV-cache mutation that was applied.</param>
public sealed record ContextSurgeryResult(
    int TokensBefore,
    int TokensAfter,
    int TurnsRemoved,
    ContextSurgeryMechanism Mechanism);
