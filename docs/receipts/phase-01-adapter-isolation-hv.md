The reviewed source archive is `aa5ba72a78ea3f9dc259576c12485e254c6653f1b38b41baeb2a47fae8987a01`. The release and native verification ran on Linux with explicitly unused displays `:226`, `:227`, and `:228` and on LEGION2 in Windows session 0. The Linux scratch checkout also ran the desktop project-reference negative control. See the paired [request](hv/phase-01-adapter-isolation/request.jsonl) and [response](hv/phase-01-adapter-isolation/response.jsonl).

OverallVerdict: DISAGREE

OverallAccuracy: 100

OverallCompleteness: 97

ValidatorIdentity: ChatGPT-6.2-SOL-HIGH-LEGION2

Task 01A EXEC-TODO-001: DISAGREE (accuracy 100, completeness 98)

Task 01D EXEC-TODO-004: DISAGREE (accuracy 100, completeness 96)

## Open evidence

- **UNKNOWN, 01A `verify-ac-behavior-desktop-1`.** `NativeDockingTests.DragToolAsync` and the current Linux XTEST receipt prove tab selection, tear-away, and pointer redock. On LEGION2, `RemoteControlDockingTests.RunAsync` verified distinct HWNDs and factory-driven float and redock. Session 0 had no readable interactive pointer. The historical Win32 gesture logs used different source, so native drag across HWNDs remains unverified.
- **UNKNOWN, 01D `ac-test-system-wait-cursor`.** `NativeDockingTests.VerifyWaitAsync` and `NativeInput.ReadCursor` support effective cursor sampling. The current Linux XTEST/XFixes receipt proves Wait and restoration over docked and floating Registers, with the tool picker usable during the block. The LEGION2 `VerifyWaitLifecycleAsync` receipt covers rendering and Avalonia cursor properties on both HWNDs during nonblocking work and overlapping success, cancellation, and failure. Effective Win32 Wait and restoration remain unverified.

No current functional FAIL was demonstrated.

## Independent layout findings

- **PASS, normal close holds the dock block through save and close replay.** `WorkbenchWindow.SaveLayoutAndCloseAsync` and the passing `ShellLifecycleTests` cover duplicate close requests, the floating-window close veto, and block release after close or save failure. The disk-backed test restores the layout while the same workspace-bound child session stays accessible, advances while the workbench is closed, and retains its state through restore. The native host receipts separately confirm Registers restoration and a fresh registration after production process restart.
- **PASS, split-document selection survives capture.** `DockLayout.ActivateDocumentBranch` propagates the clicked tab through its owner chain. The passing `Duplicate_document_group_ids_roundtrip_the_active_group` test verifies unique saved group IDs, the restored public selection, and capture and reopen after rendered clicks in both directions, including the already-selected Emulation tab.

## Adapter isolation and local verification

**PASS, `verify-ac-contract-desktop-1`.** `RetroIde.AdapterFixture.csproj`, `RunningAdapterFixture`, and the passing managed runs on both hosts establish a separate PID, a matching workspace, and execution from a directory containing only the fixture DLL, runtime config, and dependency manifest. The independent `.deps.json` lists only the fixture, and the runtime receipt lists only the fixture and framework assemblies. A real project reference to the desktop in a disposable checkout triggered the expected assertion on `Avalonia/12.1.5`. This closes the prior isolation finding at Phase 01 fixture scope.

I reviewed the supplied source and receipts without running tests. The separate LEGION2 harness reported matching snapshot hashes before and after execution, a successful Release build with 67 warnings and zero errors, 2 unit and 25 integration tests passed, and a passing input-free RemoteControl suite. LEGION2 PowerShell policy blocked the local trace invocation. Under MEMORY-HV-100 rule 6, the supplied Linux receipt separately records explicit local trace success against both QBrain inputs, with 42 test links, 32 documented public contracts, and 14 criteria. The workflow deletion and zero-workflow inventory at `e066c7325f3ad3c9a14c1310fbeba0c8b531edda` support the local-only validation policy.

**01B EXEC-TODO-002 and 01C EXEC-TODO-003 remain QBrain-accepted and regression-only.** The managed and live HTTP/stdio receipts show no regression in their accepted scope. **Phases 02 through 08 remain out of scope**, including real provider launch and reattach.
A second LEGION2 inventory checked for an isolated interactive Windows runner and confirmed that Hyper-V still had zero configured guests. [Win32 isolation findings](phase-01-reentrant-layout-hv.md#native-win32-validation-environment)
