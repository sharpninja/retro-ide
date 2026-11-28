# Emulator adapter contract

Retro IDE uses one versioned .NET contract for emulator sessions. An adapter shipped in an emulator bundle translates that contract to its backend protocol. The workbench uses the same interface for UAE, VICE, ViceSharp, and future emulator families. The bundle and installed version determine what the IDE loads. A live handshake determines what the session can do. [Bundle architecture](architecture.md#emulator-bundles-and-buckets)

## Responsibilities

| Participant | Responsibility |
| --- | --- |
| Retro IDE | Owns projects, target selection, localization, docked tools, source navigation, and command eligibility. The registered view's controller sends typed requests through CQRS to the Session Coordinator. |
| Session Coordinator | Resolves the pinned bundle, opens a session, tracks its identity and current state, and holds the installed version for the session lifetime. It projects events to the model and gives media consumers bounded streams. |
| Bundle adapter | Implements the shared contract and translates to the selected backend. Normalizes identities, capabilities, events, limits, and errors. Backend handles, IPC details, and protocol-specific address formats stay inside the adapter. |
| Emulator host | Owns guest execution and underlying resources. Enforces its operation authorization and decides whether an operation can run in the current guest state. |

## Core .NET surface

The core surface is required for every adapter. The `RetroIde.Emulation` assembly defines the factory, session, and shared data types. It depends only on the .NET runtime. The outer contract and optional ports use typed requests and results.

```csharp
public interface IEmulatorAdapterFactory
{
    ValueTask<AdapterResult<AdapterDescriptor>> DescribeAsync(CancellationToken cancellationToken);
    ValueTask<AdapterResult<IEmulatorSession>> OpenAsync(
        SessionRequest request, CancellationToken cancellationToken);
}

public interface IEmulatorSession : IAsyncDisposable
{
    SessionIdentity Identity { get; }
    ValueTask<AdapterResult<SessionState>> GetStateAsync(CancellationToken cancellationToken);
    IAsyncEnumerable<SessionEvent> ReadEventsAsync(
        EventCursor? after, CancellationToken cancellationToken);
    bool TryGetPort<TPort>(CapabilityId capability, out TPort? port)
        where TPort : class, IEmulatorPort;
    ValueTask<AdapterResult<SessionCloseResult>> CloseAsync(
        SessionCloseRequest request, CancellationToken cancellationToken);
}

public interface IEmulatorPort
{
}
```

- `AdapterDescriptor` reports the adapter ID, supported contract versions, launch or attach modes, and known target families. `AdapterContract` checks adapter identity against the manifest, checks the requested mode, and chooses the newest exact API version supported by the IDE, bundle, and adapter.
- `SessionRequest` identifies the validated target profile, requested mode, and compatible contract version. Launch uses installed bundle entry points and validated project inputs. Attach uses a configured endpoint reference. Runtime credentials stay with the connection configuration.
- `SessionIdentity` identifies the adapter, bundle version, and unique session instance. Any backend instance ID is mapped to that identity. `SessionState` contains the lifecycle and execution status, current state revision, machine and device descriptors, capability snapshot, and an event cursor for that state.
- `SessionCloseRequest` releases the IDE's connection and subscriptions. A launched session follows its declared cleanup policy. An attached host continues independently when the IDE detaches. Guest reset and power operations use the execution port and applicable host authorization.

The factory returns a usable session only after startup or attach and capability negotiation. The Emulators pane and MCP project-selection query use the same pinned binding resolver as session opening. A ready resolution lists the adapter ID, host runtime, and supported contract version. Opening keeps that installation leased and checks the initial identity, state, cursor, and close policy. Failed opens release the connection and lease. Session disposal stops subscription producers and drains control and media subscriptions before releasing the connection and bundle lease, including when a consumer is paused between items. Reconnection confirms backend instance identity and refreshes state and capabilities. A restarted or replaced backend instance gets a new session identity so a request from the previous instance cannot target it.

## Capability ports

A capability descriptor identifies a namespaced feature and version, its subject where applicable, supported operations, and limits. Port versions are independent of the version negotiated for the core session. Subjects include CPU cores, memory spaces, drives, displays, and input devices. An adapter can obtain capabilities directly from a host or derive them from its verified protocol version and supported operations. Capabilities can change during a session. The IDE updates command availability when the model observes a new capability snapshot. The adapter validates each call against the current session and the host remains authoritative.

| Optional port | Requests and data |
| --- | --- |
| Execution and timing | Run, pause, step, reset, power off, query state and timing, and configure an advertised speed or throttle mode. Instruction, cycle, and phase stepping, along with live bus observations, have separate capability declarations. |
| CPU and memory inspection | Enumerate CPUs, registers, address spaces and banks. Read or write registers and bounded address ranges. Addresses identify a space, optional bank, and offset. Machine metadata includes width, byte order, and relevant alignment rules. Reads distinguish supported side-effect-free inspection from reads that can affect guest devices. |
| Debugger and trace | List, set, enable, and remove breakpoints and watchpoints. Observe stopped events, continue from a stop, and read disassembly or instruction traces when supported. IDE-owned symbols and source mapping can use raw inspection data. |
| Video | Enumerate display outputs, capture a frame, or subscribe to a live stream. Declare dimensions, pixel format, stride, presentation timing, and format changes. Frame capture and live streaming are distinct capabilities. |
| Audio | Enumerate sources and subscribe to PCM or an advertised encoded stream with format and timestamp metadata. The IDE's volume control adjusts host playback. Guest audio controls require a separate advertised capability. |
| Input | Enumerate devices and send ordered keyboard, pointer, or controller events. Input uses the scoped session and device, with sequencing and release of held input when capture ends. |
| Media and guest storage | Enumerate device slots and compatible formats. Mount, eject, or query media using a typed artifact reference. Local files and remote uploads use declared transfer capabilities. Guest paths are separate from host paths. |
| Snapshots and replay | Save, list, and restore snapshots with compatibility metadata. Record or open a replay, query its time base and range, and seek when the recording is seekable. Live rewind requires its own capability. |
| Console and diagnostics | Attach to guest serial or console streams, read structured logs, fetch diagnostic artifacts, and send input where supported. Keep emulator diagnostics separate from guest console traffic. |
| Automation and guest services | Expose test fixtures, assertions or instrumentation, and optional guest integrations such as service or container inspection through their own capability ports. The IDE can compose supported operations for a workflow. |

For example, a memory port exposes a bounded read and an explicit mutation. A backend that supports inspection and denies writes can advertise only the read operation.

```csharp
public interface IMemoryPort : IEmulatorPort
{
    ValueTask<AdapterResult<MemoryBlock>> ReadAsync(
        MemoryReadRequest request, CancellationToken cancellationToken);
    ValueTask<AdapterResult<MutationReceipt>> WriteAsync(
        MutationRequest<MemoryWriteRequest> request, CancellationToken cancellationToken);
}
```

## Debugger machine description

The installed package may name versioned, declarative debugger presentation profiles in its `debuggerProfiles` manifest entries. Install validates each path and profile ID, checks the envelope against the manifest, and validates the supported schema inside the hash-verified archive. The installation receipt records a digest of the profile index. Profile reads check both the index and selected asset against their digests. A project pin retains the same binding and profile data for the lifetime of the session.

The Emulators pane and `emulator_get_project_bundle` show the verified profile references for the project's selected pin. These reads inspect the installed release and discard a snapshot if removal won during inspection. Opening the binding holds a session lease and resolves the profile referenced by the live machine description.

Schema 1 profiles declare `id`, `schemaVersion`, a `disassembly` address style, and a `memory` object with an `address` style, `bytesPerRow`, and `bytesPerGroup`. Each address style declares `radix` (10 or 16), `prefix`, `minimumDigits`, `upperCase`, and `notation` (`flat`, `bank-offset`, or `segment-offset`). A newer profile with a valid envelope can remain installed for newer clients. A missing, changed, unverified, or unsupported profile is unavailable to the debugger while the binding remains usable.

At launch, attach, or reconnect the adapter supplies the active machine description through the optional `retroide.machine-descriptor` 1.0 capability. The descriptor identifies the instance, CPU or CPUs, exact CPU model and variant, clock domains, default byte order, display profile, and the address width and units of each memory space. Regions carry inclusive bounds, access policy, and applicable bank, segment, mirror, or overlay identity. Bank and overlay groups identify which mapping is selected. A higher-priority overlay takes precedence. The coordinator rejects ambiguous overlaps and complete reads that would cross an active mapping boundary. Map updates carry a revision independent of the session state revision. The session reloads the descriptor and current map after an event gap. Active watches report withdrawal and restoration of the description capability, including withdrawal while a description request is in flight. Raw inspection retains its own availability. Before forwarding mapped inspection or control, the coordinator checks the latest state and capabilities after asynchronous map validation. The host checks the supplied map revision again when it executes a mapped read.

Retro IDE resolves versioned register, flag, opcode, addressing, and timing metadata for the 6502, 6809, Z80, 8080, 8086, 6800, and 68000 families. Disassembly uses the active CPU model and platform address format. Timing views label reference values separately from observed cycles, phases, and bus events. The debugger shows capability availability at the selected CPU.

The memory view displays raw bytes and typed values in separate columns. **Emulator default** uses the active address-space order or the machine or CPU default when supplied. **Little-endian** and **Big-endian** persist as user display choices. The selected order applies to typed values. Instruction decoding follows the selected CPU configuration. If the descriptor or platform profile is unavailable, the workbench identifies the limitation and exposes bounded raw inspection when the host advertises `inspect-raw` for the space, with `address-bits`, `max-read-bytes`, and optional `bytes-per-address` limits. A mapped request carries the CPU and map revision. The debugger reports a stale or invalid mapping and keeps the raw operation separately selectable.

The [package-backed debugger storyboard](design/_manifest.md#stb17-package-debugger) shows the package pin, the live description, target changes, bank selection, clock capability availability, and all three byte-order settings. QBrain tracks the CPU and view contract under `FR-RETRO-016`, `TR-RETRO-CPU-016`, and `TEST-RETRO-016`, and the descriptor contract under `FR-RETRO-017`, `TR-RETRO-MACHINE-017`, and `TEST-RETRO-017`.

## Commands, events, and streams

- **Commands and queries.** Queries return data for the current state or a revision identified in the result. A state-changing request names the session and operation ID and carries an expected revision when the operation uses state preconditions. An adapter serializes conflicting mutations and maps host revision or lease semantics where available. Ordered input uses its own sequence. A transport response, an applied command, and an observed guest state change are distinct.
- **Results.** Return typed data or a structured error with a stable code, the correlated operation ID, and relevant current state. Define codes for unsupported capability, unavailable operation, invalid arguments or state, incompatibility, permission denial, revision conflict, disconnection, timeout, cancellation, and operation failure. A timeout or disconnect can leave a mutation's outcome unknown. Reconcile against host state or an operation receipt before retrying a mutation whose effects may already have occurred.
- **Control events.** Carry session identity, event sequence, and state revision. Include lifecycle and capability changes, operation completion, stops, media changes, and diagnostics. The adapter can resume after a supported cursor. It explicitly reports a gap when resumption is unavailable or records have expired, so the coordinator can reload authoritative state and subscribe from the new cursor.
- **Media streams.** Carry stream ID, per-stream sequence, format, and timestamps in a declared clock domain. Frame consumers can skip stale frames. Audio and other ordered streams signal discontinuities. Media backpressure stays isolated from commands and control events. Disposing a consumer stops its subscription and releases its buffers.
- **Authorization and client routing.** Desktop UI, automation, and any MCP tools use the same session contract and capability checks. The view's controller still delivers results through Avalonia. An emulator or worker retains authority over its operations, credentials, and guest resources.

The execution port advertises each action by its stable operation ID, optionally per CPU, and may set a `max-count` step limit. The coordinator checks the request's session, actor, current revision, and capability before forwarding it. The same mutation lane handles mapped writes, debugger rules, input, media slots, replay, and fixtures. Ordered input carries its own capture and sequence. The host checks it independently of guest execution revisions. A lost mutation reply leaves that operation uncertain. The original actor can use the receipt port to ask whether it applied, including after a fresh attachment to the same instance. A confirmed application supplies a receipt without reissuing the command. A confirmed non-application means the host will never execute the original request later. An exact retry may reuse the operation ID. Changes to the request payload require a new ID. Hosts keep the original scope and payload bound to each operation ID within the same backend instance, including after reconnect.

When an emulator launch fails and its worker's exit remains unconfirmed, the binding returns `unknown_outcome` with the verified worker identity in `AdapterError.OutstandingLaunch`. This applies while the binding confirms startup and when Retro IDE rejects a returned session. Retro IDE records the operation ID, worker identity, package pin, and preset ID in local application data for the project. A separate local recovery store retains the receipt if the primary write fails. A journal reserved before opening the provider retains the operation across a restart. If both receipt writes fail, the binding identity is written to that journal. The original reservation still guards the project if that update fails. Open the same project and use `project_list_unconfirmed_emulator_launches` with its registered `rootId` over HTTP or stdio MCP to read the receipt across view retirement and desktop restart.

A new launch takes a project-scoped lock and checks unresolved receipts before the build. For a matching preset, the pinned binding can implement `IEmulatorLaunchRecovery` to confirm the exact worker's termination through the authority recorded at launch. A UAE continuation matches the original control endpoint and requires Stopped or a durable process-exit event for the current Faulted revision. The IDE clears a confirmed receipt and then proceeds with the launch. An unresolved receipt returns `unknown_outcome` and its identity to an authorized caller. Use the backend's authenticated controls to inspect or stop the recorded worker.

The first control subscription starts at the initial state's cursor. When the adapter reports an expired cursor or returns a sequence jump, the coordinator reports the gap, loads a snapshot that covers it, and subscribes after the snapshot's cursor. An older client can advance past unfamiliar event types using their common cursor and revision.

Video capture and continuous subscriptions are independently advertised per display. Each consumer receives its own stream identity and bounded queue. The IDE keeps the newest three frames or sixteen audio packets and checks packet size against the advertised `max-packet-bytes` limit and its own hard ceiling. A sequence gap, clock change, timestamp reset, or format change marks a discontinuity on the next delivered packet. Media queues and their producers do not take the control mutation lock.

## Compatibility and backend mapping

The bundle declares its supported adapter contract versions. The IDE loads the adapter against that contract and negotiates a common version before opening the backend session. Major changes require an explicit compatibility decision. Minor changes can add optional ports, fields, and events. Machine-specific functionality uses a namespaced, versioned extension port with a declared request and result schema. Unknown optional capabilities can be ignored by the generic IDE.

| Backend | Tested operations | Session close policy |
| --- | --- | --- |
| UAE Developer | Launch through the authenticated control service, observe native FS-UAE startup, read session state, and reattach to the same worker across desktop restart. The binding uses the service's startup lease and reads lifecycle events. The tested binding exposes no optional capability ports. [UAE Developer](https://github.com/sharpninja/uae-developer) | Detach releases the IDE connection. The control service owns the worker and handles explicit stop. |
| VICE | Launch the packaged `x64sc` and negotiate the v2 binary monitor. The tested binding exposes bounded raw memory and CPU register reads. It verified instance identity on reattach and continued inspecting a sibling after a worker stopped. [VICE binary monitor](https://vice-emu.sourceforge.io/vice_13.html) | The shipped preset detaches and preserves the worker. The binding also supports stopping an owned process when its launch policy requests it. |
| ViceSharp | Attach to an existing configured gRPC session. The validated operations are raw memory, CPU register reads, and observed cycle timing at the C64 PAL reference frequency. The timing response can omit a clock phase. The binding withdraws its ports after control loss. [ViceSharp host protocol](https://github.com/sharpninja/vice-sharp/blob/main/src/ViceSharp.Protocol/Protos/emulator_host.proto) | Detach releases the client channel. The external host owns the instance. |

The VICE and ViceSharp bindings retain raw inspection when the machine description is unsupported. Frame capture and continuous video are separate capabilities in the shared contract. The VICE monitor supports a single-frame display request at the protocol level. The current bindings advertise neither frame capture nor continuous video. Audio and guest input also require their own advertised ports and verification.

Verify the shared contract against an in-memory fixture and then each distributed backend on its supported hosts. Cover launch and attach, capability changes, command conflicts, event gaps, stream backpressure, disconnects, and at least one current use case for each advertised port. Add a fixture for a new capability and confirm that an older client still handles the base session. QBrain tracks this contract under `FR-RETRO-010`, `TR-RETRO-ADAPTER-010`, and `TEST-RETRO-010`.
