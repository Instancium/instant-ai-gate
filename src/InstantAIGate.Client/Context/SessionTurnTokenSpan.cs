namespace InstantAIGate.Client.Context;

/// <summary>
/// Token range occupied by one completed turn inside the session KV-cache.
/// WHY THE SDK OWNS THIS: the Data Plane exposes only the aggregate cached token count through
/// GetSessionTokenCount and keeps turn boundaries server-side (GetSessionPrefixTokens is not part
/// of the hub contract), so context surgery cannot address individual turns without a
/// client-maintained ledger. Positions are half-open: [StartPos, EndPos).
/// </summary>
/// <param name="TurnIndex">Zero-based ordinal of the turn within the current ledger generation.</param>
/// <param name="StartPos">Token position where the turn began, equal to the previous verified end.</param>
/// <param name="EndPos">Token position observed after the turn was decoded and verified.</param>
public sealed record SessionTurnTokenSpan(int TurnIndex, int StartPos, int EndPos);
