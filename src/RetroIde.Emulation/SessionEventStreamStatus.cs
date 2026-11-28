namespace RetroIde.Emulation;

/// <summary>Reports event transport availability at the current cursor without advancing event history.</summary>
/// <remarks>TEST-RETRO-010#ac-test-control-semantics; TEST-RETRO-002#verify-ac-capability-negotiation.</remarks>
public sealed record SessionEventStreamStatus(EventCursor Cursor, ulong StateRevision, bool Available) : SessionEvent(Cursor, StateRevision);
