This review covers the live split-tab fix before the adapter isolation fixture was moved into a separate executable. See the paired [request](hv/phase-01-live-split/request.jsonl) and [response](hv/phase-01-live-split/response.jsonl).

# Phase 01 hostile validation

OverallVerdict: DISAGREE
OverallAccuracy: 100
OverallCompleteness: 97
ValidatorIdentity: ChatGPT-6.2-SOL-HIGH-LEGION2

Task 01A EXEC-TODO-001: DISAGREE (accuracy 100, completeness 97)
Task 01D EXEC-TODO-004: DISAGREE (accuracy 100, completeness 96)

## Layout findings

- **PASS: Dock input stays blocked through normal close.** `WorkbenchWindow.SaveLayoutAndCloseAsync` holds the block from capture through replayed `Close()`. The current `ShellLifecycleTests` cover duplicate close requests, the direct floating-window close veto, and block release after close and after a save failure. The layout fixture verifies disk-backed restore and emulator fixture state continuity while the workbench is closed. The production receipt separately verifies restored Registers selection and a fresh registration after process restart.
- **PASS: Split-document selection follows the rendered tab and survives capture.** `DockLayout.ActivateDocumentBranch` propagates document focus through the owner chain to its own root. `Duplicate_document_group_ids_roundtrip_the_active_group` retains the prior duplicate-ID and restored-accessor assertions. The earlier rendered click left `SelectedDocumentId` at Emulation. The passing headless test now clicks Disassembly and then the other group’s already-selected Emulation tab, verifying the public selection and in-memory capture/reopen in both directions.

## Open evidence

- **UNKNOWN, 01A Win32 docking gesture.** `NativeDockingTests.DragToolAsync` and the current X11/XTEST receipt prove tab selection, tear-away, and pointer redock. The LEGION2 `RemoteControlDockingTests.RunAsync` receipt proves distinct HWNDs and factory-driven float/redock. Session 0 had no readable pointer, and the historical Win32 gesture logs used different source.
- **UNKNOWN, 01A adapter dependency isolation.** `NativeDockingTests.RunAsync` carries the `verify-ac-contract-desktop-1` trace link. The supplied runs prove desktop startup on both hosts. The excerpts and receipts provide no adapter dependency or assembly-load check.
- **UNKNOWN, 01D effective Win32 Wait cursor.** `RemoteControlDockingTests.VerifyWaitLifecycleAsync` verifies rendered frames and Avalonia cursor properties on both HWNDs during background work and overlapping success, cancellation, and failure. Effective Wait and restoration were sampled on current X11 using XTEST input and XFixes. Session 0 could not sample the Win32 pointer.
- **UNKNOWN, optional observation.** `WorkbenchWindow.OnClosing` permits OS shutdown and `Closed` requests save cancellation. The supplied tests leave forced shutdown during a pending save unexercised. This is outside the Phase 01 gate.

No current functional failure was demonstrated. The separate LEGION2 harness verified snapshot hashes before and after execution, built Release with 64 warnings and zero errors, and passed 2 unit and 25 integration tests plus the input-free RemoteControl suite. I reviewed the supplied source and receipts without running tests. LEGION2 PowerShell policy blocked the independent trace invocation. Under MEMORY-HV-100 rule 6, the supplied current Linux receipt verifies the explicitly invoked local trace against both QBrain inputs, covering 41 links, 32 documented public contracts, and 14 criteria. Commit `e066c7325f3ad3c9a14c1310fbeba0c8b531edda` and the zero-workflow HEAD inventory resolve the GitHub pipeline question.

**01B EXEC-TODO-002 and 01C EXEC-TODO-003 remain QBrain-accepted and regression-only.** The current managed and live HTTP/stdio receipts show no regression in the accepted shared dispatch and MCP parity scope. **Phases 02 through 08 remain out of scope.**