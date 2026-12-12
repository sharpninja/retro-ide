This review covers the close and restored-group changes before the additional live-tab selection fix. The GitHub Actions workflow was removed in `e066c7325f3ad3c9a14c1310fbeba0c8b531edda`. The published branch has no workflow definitions. See the paired [request](hv/phase-01-close-and-selection/request.jsonl) and [response](hv/phase-01-close-and-selection/response.jsonl).

# Phase 01 hostile validation

OverallVerdict: DISAGREE

OverallAccuracy: 100

OverallCompleteness: 97

ValidatorIdentity: ChatGPT-6.2-SOL-HIGH-LEGION2

Task 01A EXEC-TODO-001: DISAGREE (accuracy 100, completeness 97)

Task 01D EXEC-TODO-004: DISAGREE (accuracy 100, completeness 96)

## 01D layout findings

- **PASS: Dock input stays blocked through normal close.** Previously, `InteractionBlocks.RunAsync` released the block before `SaveLayoutAndCloseAsync` yielded and replayed `Close()`. The current `WorkbenchWindow.cs` begins the block before capture and releases it in `finally` after replay. `Layout_reopens_with_tool_and_document_selection_while_session_survives` changed from failing the held-through-close assertion to passing. It also checks duplicate close requests, the floating window’s direct-close veto, and block release. `Close_finishes_and_clears_its_block_when_layout_save_fails` passed. Both layout tests passed on the current Linux source and in the independent Windows managed suite.
- **PASS: The public accessor agrees with the restored active split group.** Previously, `DockLayout.SelectedDocumentId` read the first document group and returned `start`. The current `FindSelectedDocument` follows the active branch first. `Duplicate_document_group_ids_roundtrip_the_active_group` reproduced the `start` mismatch before the change and now verifies that both the restored Dock model and the public accessor report `emulation`.
- **UNKNOWN: Forced shutdown during an in-flight save.** `WorkbenchWindow.OnClosing` permits application and OS shutdown, `TrackFloatingInteraction` permits owner-driven float closure, and `Closed` requests save cancellation. An already closed window skips replay, and cleanup releases the close block if the dispatcher resumes the save continuation. The current receipts cover normal close with a float, save failure, and operation cancellation. They leave the forced-shutdown path during a pending save unexercised.

The layout fixture verifies that the emulator session remains accessible and can advance while the workbench is closed. The production restart receipt separately verifies restored selection and a fresh registration. Managed and RemoteControl tests cover background work, overlap, paint, and cursor override cleanup after success, failure, and cancellation. Current X11 evidence adds effective Wait and restoration on both surfaces, plus native keyboard and menu command parity.

## Remaining evidence gaps

- **UNKNOWN · 01A Win32 gesture.** `NativeDockingTests.DragToolAsync` proves tab selection, tear-away, and redock on current X11/XTEST. The independent Win32 `RemoteControlDockingTests.RunAsync` proves distinct HWNDs and factory-driven float/redock. Session 0 supplied no cross-HWND pointer gesture. The earlier Win32 pointer run used different source.
- **UNKNOWN · 01D effective Win32 cursor.** `RemoteControlDockingTests.VerifyWaitLifecycleAsync` checks Avalonia’s `Cursor` property and a rendered frame on both HWNDs. The Session 0 receipt reports native pointer access unavailable. Current effective cursor sampling comes from X11/XTEST, and the earlier Win32 samples remain historical.
- **UNKNOWN · GitHub pipeline absence.** The current receipts establish local verification. The prior report names `.github/workflows/phase01.yml`, and the supplied current excerpt and delta provide no repository inventory or deletion receipt establishing its removal.

The separate LEGION2 harness verified snapshot hashes before and after execution, built Release with 64 warnings and zero errors, passed 2 unit and 25 integration tests, and ran the input-free RemoteControl suite. I reviewed those receipts. Under **MEMORY-HV-100 rule 6**, the current archive’s local Linux trace supplies the evidence after LEGION2 PowerShell policy blocked the independent trace invocation. Both QBrain inputs verified 41 links, 32 documented public contracts, and 14 criteria.

**01B EXEC-TODO-002 and 01C EXEC-TODO-003 remain QBrain-accepted and regression-only.** The current managed suite and live HTTP/stdio focus and shutdown receipts show no regression in the accepted shared dispatch and MCP parity scope. **Phases 02 through 08 remain out of scope.**