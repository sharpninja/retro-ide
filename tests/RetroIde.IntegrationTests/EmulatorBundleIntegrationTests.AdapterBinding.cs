using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using RetroIde.Application.Emulators;
using RetroIde.Application.Workspaces;
using RetroIde.Emulation;
using Xunit;

namespace RetroIde.IntegrationTests;

public sealed partial class EmulatorBundleIntegrationTests
{
    /// <summary>Verifies that an opened session holds the exact package selected by its project.</summary>
    /// <remarks>TEST-RETRO-010#ac-test-session-contract; TEST-RETRO-017#ac-test-machine-descriptor-contract.</remarks>
    [Theory]
    [InlineData(SessionMode.Launch, SessionClosePolicy.StopOwnedHost)]
    [InlineData(SessionMode.Attach, SessionClosePolicy.Detach)]
    public async Task Selected_project_binding_opens_with_its_close_policy_and_owns_the_bundle_lease(
        SessionMode mode, SessionClosePolicy policy)
    {
        using var root = new BundleStoreFixture();
        var token = root.CancellationToken;
        var (workspace, project, installation) = await PrepareSelectedBindingAsync(root).ConfigureAwait(true);
        var factory = new BindingFixture(installation.Manifest.AdapterId, policy);
        EmulatorConnection target = mode == SessionMode.Launch
            ? new EmulatorConnection.Launch("emulator", ["--profile", "fixture"], policy)
            : new EmulatorConnection.Attach("fixture.endpoint");
        var result = await workspace.OpenSelectedAsync(project, new EmulatorSessionPlan("fixture-profile", target), path =>
        {
            Assert.Equal(installation.EntryPoint("binding"), path, StringComparer.Ordinal);
            return factory;
        }, token).ConfigureAwait(true);
        Assert.True(result.Succeeded, result.Error?.Message);
        var running = result.Value!;
        await using (running.ConfigureAwait(true))
        {
            Assert.Equal(policy, running.InitialState.ClosePolicy);
            Assert.Equal(FirstPin.Version, running.Connection.Identity.BundleVersion, StringComparer.Ordinal);
            var snapshot = (await running.Control.ReadAsync(token).ConfigureAwait(true)).Value;
            Assert.NotNull(snapshot);
            Assert.Equal(running.InitialState.Cursor, snapshot.Cursor);
            Assert.Equal(MachineDebugAdapterFixture.DescriptorCapability, Assert.Single(snapshot.Capabilities.Items));
            var machine = await running.Control.DescribeMachineAsync(new(running.InitialState.Identity, Guid.NewGuid(), "desktop", null), token)
                .ConfigureAwait(true);
            Assert.True(machine.Succeeded, machine.Error?.Message);
            Assert.Equal(mode == SessionMode.Launch ? "mc68040" : "mc68030", machine.Value!.Cpus[0].Variant, StringComparer.Ordinal);
            var verifiedProfile = running.ReadDebuggerProfile(machine.Value);
            Assert.Equal("$", verifiedProfile.Value?.Disassembly.Prefix, StringComparer.Ordinal);
            Assert.Equal(16, verifiedProfile.Value?.BytesPerRow);
            var foreign = machine.Value with { Session = machine.Value.Session with { InstanceId = Guid.NewGuid() } };
            Assert.Equal(AdapterErrorCodes.Incompatible, running.ReadDebuggerProfile(foreign).Error?.Code, StringComparer.Ordinal);
            Assert.Equal(AdapterApi, factory.Request?.ContractVersion);
            if (mode == SessionMode.Launch)
            {
                var launch = Assert.IsType<SessionTarget.Launch>(factory.Request?.Target);
                Assert.Equal(installation.EntryPoint("emulator"), launch.ExecutablePath, StringComparer.Ordinal);
                Assert.Equal(["--profile", "fixture"], launch.Arguments);
            }
            else
            {
                var attach = Assert.IsType<SessionTarget.Attach>(factory.Request?.Target);
                Assert.Equal("fixture.endpoint", attach.EndpointReference, StringComparer.Ordinal);
            }

            Assert.Equal(EmulatorBundleStore.Removal.InUse,
                root.Store.Remove(FirstPin, RuntimeInformation.RuntimeIdentifier, token));
            var operation = Guid.NewGuid();
            var closed = await running.Connection.CloseAsync(new SessionCloseRequest(running.Connection.Identity, operation, "desktop"),
                token).ConfigureAwait(true);
            Assert.Equal(new SessionCloseResult(operation, policy), closed.Value);
        }

        Assert.True(factory.Session?.Disposed);
        Assert.Equal(EmulatorBundleStore.Removal.Removed, root.Store.Remove(FirstPin, RuntimeInformation.RuntimeIdentifier, token));
    }

    /// <summary>Verifies that a reconnect never returns a different backend as the original instance.</summary>
    /// <remarks>TEST-RETRO-010#ac-test-session-contract.</remarks>
    [Fact]
    public async Task Reconnect_to_a_replacement_instance_disposes_the_new_connection_and_releases_its_lease()
    {
        using var root = new BundleStoreFixture();
        var token = root.CancellationToken;
        var (workspace, project, installation) = await PrepareSelectedBindingAsync(root).ConfigureAwait(true);
        var expected = new SessionIdentity(installation.Manifest.AdapterId, FirstPin.Bundle, FirstPin.Version, Guid.NewGuid());
        var factory = new BindingFixture(expected.AdapterId, SessionClosePolicy.Detach);
        var target = new EmulatorConnection.Attach("fixture.endpoint", expected);

        var result = await workspace.OpenSelectedAsync(project, new EmulatorSessionPlan("fixture-profile", target), _ => factory, token)
            .ConfigureAwait(true);

        Assert.False(result.Succeeded);
        Assert.Equal(AdapterErrorCodes.Incompatible, result.Error!.Code, StringComparer.Ordinal);
        Assert.True(factory.Session?.Disposed);
        Assert.Equal(expected, Assert.IsType<SessionTarget.Attach>(factory.Request?.Target).ExpectedInstance);
        Assert.Equal(EmulatorBundleStore.Removal.Removed, root.Store.Remove(FirstPin, RuntimeInformation.RuntimeIdentifier, token));
    }

    /// <summary>A worker remains provisional until the workbench verifies its first state.</summary>
    /// <remarks>TEST-RETRO-010#ac-test-control-semantics.</remarks>
    [Theory]
    [InlineData(SessionMode.Launch, false, true, AdapterErrorCodes.Disconnected)]
    [InlineData(SessionMode.Launch, true, true, AdapterErrorCodes.Cancelled)]
    [InlineData(SessionMode.Launch, false, false, AdapterErrorCodes.UnknownOutcome)]
    [InlineData(SessionMode.Attach, false, true, AdapterErrorCodes.Disconnected)]
    public async Task Rejected_initial_state_aborts_only_the_worker_created_by_the_request(
        SessionMode mode, bool cancel, bool confirmsAbort, string expected)
    {
        using var root = new BundleStoreFixture();
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(root.CancellationToken);
        var (workspace, project, installation) = await PrepareSelectedBindingAsync(root).ConfigureAwait(true);
        var factory = new BindingFixture(installation.Manifest.AdapterId, SessionClosePolicy.Detach)
        {
            InitialReadFailure = () =>
            {
                if (cancel)
                {
                    operation.Cancel();
                    operation.Token.ThrowIfCancellationRequested();
                }
                return new(AdapterErrorCodes.Disconnected, "The initial worker state could not be read.");
            },
            ConfirmsAbort = confirmsAbort,
        };
        EmulatorConnection target = mode == SessionMode.Launch
            ? new EmulatorConnection.Launch("emulator", [], SessionClosePolicy.Detach)
            : new EmulatorConnection.Attach("fixture.endpoint");
        var result = await workspace.OpenSelectedAsync(project, new("fixture-profile", target), _ => factory, operation.Token)
            .ConfigureAwait(true);

        Assert.False(result.Succeeded);
        var session = Assert.IsType<ConnectionFixture>(factory.Session);
        Assert.Equal(mode == SessionMode.Launch ? session.Identity : null, session.AbortRequest?.Session);
        Assert.Null(session.CloseRequest);
        Assert.True(session.Disposed);
        Assert.Equal(expected, result.Error?.Code, StringComparer.Ordinal);
        Assert.Equal(confirmsAbort ? null : session.Identity, result.Error?.OutstandingLaunch);
        if (!confirmsAbort)
            Assert.Equal(session.AbortRequest?.OperationId, result.Error?.OperationId);
        Assert.Equal(EmulatorBundleStore.Removal.Removed,
            root.Store.Remove(FirstPin, RuntimeInformation.RuntimeIdentifier, root.CancellationToken));
    }

    /// <summary>Verifies incompatible package bindings are rejected before starting a host.</summary>
    /// <remarks>TEST-RETRO-010#ac-test-session-contract.</remarks>
    [Fact]
    public async Task A_mismatched_installed_binding_cannot_open_an_emulator_session()
    {
        using var root = new BundleStoreFixture();
        var token = root.CancellationToken;
        var (workspace, project, _) = await PrepareSelectedBindingAsync(root).ConfigureAwait(true);
        var factory = new BindingFixture("unregistered-adapter", SessionClosePolicy.StopOwnedHost);
        var target = new EmulatorConnection.Launch("emulator", [], SessionClosePolicy.StopOwnedHost);

        var result = await workspace.OpenSelectedAsync(project, new EmulatorSessionPlan("fixture-profile", target), _ => factory, token)
            .ConfigureAwait(true);

        Assert.False(result.Succeeded);
        Assert.Equal(AdapterErrorCodes.Incompatible, result.Error!.Code, StringComparer.Ordinal);
        Assert.Null(factory.Request);
        Assert.Equal(EmulatorBundleStore.Removal.Removed, root.Store.Remove(FirstPin, RuntimeInformation.RuntimeIdentifier, token));
    }

    /// <summary>Checks that project inspection and opening resolve the same verified bundle and report when it is removed.</summary>
    /// <remarks>TEST-RETRO-010#ac-test-session-contract.</remarks>
    [Fact]
    public async Task Removing_the_pinned_installation_retains_the_selection_and_prevents_session_activation()
    {
        using var root = new BundleStoreFixture();
        var token = root.CancellationToken;
        var (workspace, project, installation) = await PrepareSelectedBindingAsync(root).ConfigureAwait(true);
        var selected = workspace.ReadSelection(project);
        Assert.Equal(FirstPin, selected.Selection?.Active);
        var binding = Assert.IsType<EmulatorWorkspace.ProjectBinding>(selected.Binding);
        Assert.Equal("ready", binding.Status, StringComparer.Ordinal);
        Assert.Equal(installation.Manifest.AdapterId, binding.AdapterId, StringComparer.Ordinal);
        Assert.Equal(RuntimeInformation.RuntimeIdentifier, binding.RuntimeIdentifier, StringComparer.Ordinal);
        Assert.Equal("1.0", binding.ContractVersion, StringComparer.Ordinal);
        Assert.Equal(new DebuggerProfileReference("amiga-aga", 1), Assert.Single(binding.VerifiedDebuggerProfiles!));

        Assert.Equal(EmulatorBundleStore.Removal.Removed, root.Store.Remove(FirstPin, RuntimeInformation.RuntimeIdentifier, token));
        var missing = workspace.ReadSelection(project);
        Assert.Equal(FirstPin, missing.Selection?.Active);
        Assert.Equal(AdapterErrorCodes.Unavailable, missing.Binding?.Status, StringComparer.Ordinal);
        var launch = new EmulatorConnection.Launch("emulator", [], SessionClosePolicy.StopOwnedHost);
        var result = await workspace.OpenSelectedAsync(project, new("fixture-profile", launch),
            _ => throw new InvalidOperationException("An unavailable bundle must not activate."), token).ConfigureAwait(true);
        Assert.Equal(AdapterErrorCodes.Unavailable, result.Error?.Code, StringComparer.Ordinal);
    }

    /// <remarks>TEST-RETRO-009#ac-test-bundle-versions; TEST-RETRO-015#ac-test-mcp-same-instance.</remarks>
    [Fact]
    public async Task Removing_a_bundle_does_not_wait_for_a_metadata_snapshot_or_publish_an_old_binding()
    {
        using var root = new BundleStoreFixture();
        var (workspace, project, _) = await PrepareSelectedBindingAsync(root).ConfigureAwait(true);
        var runtime = RuntimeInformation.RuntimeIdentifier;
        var inspected = root.Store.Inspect(FirstPin, runtime, AdapterApi, installation =>
        {
            Assert.Equal(FirstPin, installation.Receipt.Pin);
            Assert.Equal(EmulatorBundleStore.Removal.Removed, root.Store.Remove(FirstPin, runtime, root.CancellationToken));
            return installation;
        });

        Assert.Null(inspected);
        Assert.Equal(FirstPin, workspace.ReadSelection(project).Selection?.Active);
        Assert.Equal(AdapterErrorCodes.Unavailable, workspace.ReadSelection(project).Binding?.Status, StringComparer.Ordinal);
    }

    private static async Task<(EmulatorWorkspace Workspace, WorkspaceExplorer.Root Project, EmulatorBundleStore.InstalledBundle Installation)>
        PrepareSelectedBindingAsync(BundleStoreFixture root)
    {
        var runtime = RuntimeInformation.RuntimeIdentifier;
        var executable = OperatingSystem.IsWindows() ? "bin/uae.exe" : "bin/uae";
        using var zip = Archive(("adapter/Uae.dll", 0), (executable, 0x81ed), ("profiles/amiga-aga.json", 0));
        var bytes = ReleaseManifest(FirstPin, Digest(zip));
        if (OperatingSystem.IsWindows())
            bytes = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace(WindowsHash, Digest(zip), StringComparison.Ordinal));
        var installed = await root.Store.InstallAsync(FirstPin, runtime, AdapterApi, bytes, zip, root.CancellationToken).ConfigureAwait(false);
        var workspace = new EmulatorWorkspace(root.Directory, NullLogger.Instance);
        var folder = Directory.CreateDirectory(Path.Combine(root.Directory, "project")).FullName;
        var project = new WorkspaceExplorer.Root(Guid.NewGuid(), WorkspaceExplorer.RootKind.Project, folder);
        await workspace.SelectAsync(project, FirstPin, false, root.CancellationToken).ConfigureAwait(false);
        return (workspace, project, installed);
    }

    private sealed class BindingFixture(string adapterId, SessionClosePolicy policy) : IEmulatorAdapterFactory
    {
        internal SessionRequest? Request { get; private set; }
        internal ConnectionFixture? Session { get; private set; }
        internal Func<AdapterError>? InitialReadFailure { get; init; }
        internal bool ConfirmsAbort { get; init; } = true;

        public ValueTask<AdapterResult<AdapterDescriptor>> DescribeAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(AdapterResult<AdapterDescriptor>.Success(new(adapterId, [AdapterApi], [SessionMode.Attach, SessionMode.Launch],
                ["68000"])));

        public ValueTask<AdapterResult<IEmulatorSession>> OpenAsync(SessionRequest request, CancellationToken cancellationToken)
        {
            Request = request;
            Session = new ConnectionFixture(new SessionIdentity(adapterId, request.BundleId, request.BundleVersion, Guid.NewGuid()), policy)
            {
                InitialReadFailure = InitialReadFailure,
                ConfirmsAbort = ConfirmsAbort,
            };
            return ValueTask.FromResult(AdapterResult<IEmulatorSession>.Success(Session));
        }
    }

    private sealed class ConnectionFixture(SessionIdentity identity, SessionClosePolicy policy) :
        IEmulatorSession, IMachineDescriptorPort, IProvisionalEmulatorLaunch
    {
        public SessionIdentity Identity { get; } = identity;
        internal bool Disposed { get; private set; }
        internal SessionCloseRequest? AbortRequest { get; private set; }
        internal SessionCloseRequest? CloseRequest { get; private set; }
        internal Func<AdapterError>? InitialReadFailure { get; init; }
        internal bool ConfirmsAbort { get; init; }

        public ValueTask<AdapterResult<SessionState>> GetStateAsync(CancellationToken cancellationToken) =>
            ValueTask.FromResult(InitialReadFailure is { } fail
                ? AdapterResult<SessionState>.Failure(fail())
                : AdapterResult<SessionState>.Success(new(Identity, SessionLifecycle.Connected, ExecutionStatus.Paused,
                    1, policy, new CapabilitySnapshot(1, [MachineDebugAdapterFixture.DescriptorCapability]), new EventCursor(Identity, 1))));

        public ValueTask<AdapterResult<MachineDescriptor>> DescribeAsync(SessionOperation scope, CancellationToken cancellationToken)
        {
            var machine = MachineDebugAdapterFixture.DescribeTarget(Identity);
            if (policy == SessionClosePolicy.Detach)
                machine = machine with { Cpus = machine.Cpus.SetItem(0, machine.Cpus[0] with { Model = "68030", Variant = "mc68030" }) };
            return ValueTask.FromResult(AdapterResult<MachineDescriptor>.Success(machine));
        }

        public IAsyncEnumerable<SessionEvent> ReadEventsAsync(EventCursor? after, CancellationToken cancellationToken) =>
            AsyncEnumerable.Empty<SessionEvent>();

        public bool TryGetPort<TPort>(CapabilityId capability, [NotNullWhen(true)] out TPort? port) where TPort : class, IEmulatorPort
        {
            port = capability == IMachineDescriptorPort.Capability ? this as TPort : null;
            return port is not null;
        }

        public ValueTask<AdapterResult<SessionCloseResult>> CloseAsync(SessionCloseRequest request, CancellationToken cancellationToken)
        {
            CloseRequest = request;
            return ValueTask.FromResult(AdapterResult<SessionCloseResult>.Success(new(request.OperationId, policy)));
        }

        public ValueTask<AdapterResult<SessionCloseResult>> AbortLaunchAsync(SessionCloseRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AbortRequest = request;
            return ValueTask.FromResult(ConfirmsAbort
                ? AdapterResult<SessionCloseResult>.Success(new(request.OperationId, SessionClosePolicy.StopOwnedHost))
                : AdapterResult<SessionCloseResult>.Failure(new(AdapterErrorCodes.Disconnected, "Worker exit was not confirmed.")));
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
