using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using RetroIde.Application.Workspaces;
using RetroIde.Emulation;
using Source = RetroIde.Application.Emulators.EmulatorBucketCatalog.Source;
using Pin = RetroIde.Application.Emulators.EmulatorBundleStore.Pin;
using Project = RetroIde.Application.Workspaces.WorkspaceExplorer.Root;

namespace RetroIde.Application.Emulators;

/// <summary>Composes the local emulator catalog used by authorized workbench operations.</summary>
internal sealed class EmulatorWorkspace
{
    private static Version AdapterApi => AdapterContract.CurrentVersion;
    private static readonly HttpClient DownloadClient = new();
    private readonly string _root;
    private readonly ILogger _logger;
    private readonly EmulatorBucketConfiguration _configuration;
    private readonly EmulatorBucketCatalog _catalog;
    private readonly EmulatorBundleStore _store;
    private readonly EmulatorBundleInstaller _installer;
    private readonly UnconfirmedLaunchStore _unconfirmed;

    internal EmulatorWorkspace(string root, ILogger logger)
    {
        _root = root;
        _logger = logger;
        _configuration = new(root);
        _catalog = new(root);
        _store = new(root);
        _installer = new(_catalog, _store, DownloadClient);
        _unconfirmed = new(root, logger);
    }

    internal async Task<CatalogState> ReadAsync(CancellationToken token)
    {
        var buckets = new List<BucketState>();
        foreach (var source in _configuration.Read())
        {
            var snapshot = await _catalog.ReadCachedAsync(source, token).ConfigureAwait(false);
            buckets.Add(Project(source, snapshot));
        }
        return new CatalogState(RuntimeInformation.RuntimeIdentifier, AdapterApi.ToString(), buckets.ToArray());
    }

    internal async Task<BucketState> ConfigureAsync(string id, string repository, CancellationToken token)
    {
        if (!Uri.TryCreate(repository, UriKind.Absolute, out var uri))
            throw new ArgumentException("Use an absolute Git repository URL.", nameof(repository));
        var source = new Source(id, uri);
        await _configuration.ConfigureAsync(source, token).ConfigureAwait(false);
        return Project(source, snapshot: null);
    }

    internal async Task<BucketState> RefreshAsync(string id, CancellationToken token)
    {
        var source = SourceFor(id);
        var snapshot = await _catalog.RefreshAsync(source, token).ConfigureAwait(false);
        return Project(source, snapshot);
    }

    internal async Task<BucketChange> RemoveAsync(string id, CancellationToken token)
    {
        await _configuration.RemoveAsync(id, token).ConfigureAwait(false);
        return new BucketChange(id);
    }

    internal InstalledState[] Installed(CancellationToken token) =>
        _store.Inventory(RuntimeInformation.RuntimeIdentifier, ReportFailure, token).Select(ProjectInstall).ToArray();

    internal async Task<InstalledState> InstallAsync(Pin pin, CancellationToken token)
    {
        pin = Normalize(pin);
        if (_store.Resolve(pin, RuntimeInformation.RuntimeIdentifier, AdapterApi) is { } existing)
            return ProjectInstall(existing);
        return await InstallAsync(SourceFor(pin.Bucket), pin, token).ConfigureAwait(false);
    }

    internal async Task<InstalledState> UpdateAsync(Pin current, Pin target, CancellationToken token)
    {
        current = Normalize(current);
        target = Normalize(target);
        if (!string.Equals(current.Bucket, target.Bucket, StringComparison.Ordinal) ||
            !string.Equals(current.Bundle, target.Bundle, StringComparison.Ordinal) ||
            string.Equals(current.Version, target.Version, StringComparison.Ordinal))
            throw new Rejected("emulator_bundle_update_invalid", "Choose a different catalog release of the same bundle.");
        using var original = _store.Acquire(current, RuntimeInformation.RuntimeIdentifier, AdapterApi)
            ?? throw new Rejected("emulator_bundle_missing", "The original bundle release is not installed.");
        var source = SourceFor(target.Bucket);
        var snapshot = await _catalog.ReadCachedAsync(source, token).ConfigureAwait(false);
        if (snapshot is null || !snapshot.Releases.Any(release => release.Pin == target))
            throw new Rejected("emulator_bundle_update_changed", "Refresh the catalog and select its current bundle release.");
        return await InstallAsync(source, target, token).ConfigureAwait(false);
    }

    internal RemovalState RemoveBundle(Pin pin, CancellationToken token)
    {
        pin = Normalize(pin);
        return _store.Remove(pin, RuntimeInformation.RuntimeIdentifier, token) switch
        {
            EmulatorBundleStore.Removal.InUse => throw new Rejected("emulator_bundle_in_use", "A running session holds this bundle release."),
            EmulatorBundleStore.Removal.Missing => throw new Rejected("emulator_bundle_missing", "This bundle release is not installed."),
            _ => new RemovalState(pin),
        };
    }

    internal SelectionState ReadSelection(Project project) => ProjectSelection(project.Id, Selection(project).Read());

    internal Task<FileStream> LockProjectAsync(Project project, CancellationToken token) =>
        BundleFileLock.OpenProjectAsync(_root, project.Path, token);

    internal Task<FileStream> LockLaunchAsync(Project project, CancellationToken token) =>
        BundleFileLock.OpenProjectAsync(_root, project.Path, token, "project-launch-locks");

    internal Task<ProjectLaunchCatalog.Snapshot> SelectPresetAsync(Project project, string id, string? expectedRevision, CancellationToken token) =>
        ProjectLaunchCatalog.SelectAsync(project.Path, _root, id, expectedRevision, token);

    internal bool IsSelectedPin(Project project, Pin pin) => Selection(project).Read()?.Active == pin;

    internal Pin? ReadPresetPin(Project project, ProjectLaunchPreset preset)
    {
        var selected = Selection(project).Read()?.Active;
        return selected is { } pin && string.Equals(pin.Bucket, preset.BucketId, StringComparison.Ordinal) &&
            string.Equals(pin.Bundle, preset.BundleId, StringComparison.Ordinal) ? pin : null;
    }

    internal async Task<AdapterError?> VerifyPresetAsync(Pin pin, ProjectLaunchPreset preset, CancellationToken token)
    {
        var binding = ResolveBinding(() => _store.Acquire(pin, RuntimeInformation.RuntimeIdentifier, AdapterApi));
        if (!binding.Succeeded)
            return binding.Error;
        if (!string.Equals(binding.Value.Installation.Manifest.AdapterId, preset.AdapterId, StringComparison.Ordinal))
        {
            binding.Value.Dispose();
            return new(AdapterErrorCodes.Incompatible, "The pinned bundle does not implement the preset's adapter.");
        }
        try
        {
            return await EmulatorSessionCoordinator.VerifyTargetAsync(binding.Value, preset.Plan, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (RuntimeFailures.CanRecover(error))
        {
            ReportFailure(error);
            return new(AdapterErrorCodes.Incompatible, "The pinned emulator binding could not be inspected.");
        }
    }

    internal Task<AdapterResult<PinnedEmulatorSession>> OpenSelectedAsync(Project project, EmulatorSessionPlan plan,
        Func<string, IEmulatorAdapterFactory> activateBinding, CancellationToken token) =>
        OpenProjectBindingAsync(project, plan, activateBinding, expected: null, Guid.NewGuid(), "desktop", token);

    internal Task<AdapterResult<PinnedEmulatorSession>> OpenCapturedAsync(Project project, Pin expected,
        EmulatorSessionPlan plan, CancellationToken token, Guid? operationId = null, string actor = "desktop") =>
        OpenProjectBindingAsync(project, plan, activateBinding: null, expected, operationId ?? Guid.NewGuid(), actor, token);

    private async Task<AdapterResult<PinnedEmulatorSession>> OpenProjectBindingAsync(Project project, EmulatorSessionPlan plan,
        Func<string, IEmulatorAdapterFactory>? activateBinding, Pin? expected, Guid operationId, string actor, CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return AdapterResult<PinnedEmulatorSession>.Failure(new(AdapterErrorCodes.Cancelled, "Opening the emulator session was cancelled."));
        Pin? pin;
        try { pin = Selection(project).Read()?.Active; }
        catch (Exception error) when (RuntimeFailures.CanRecover(error))
        {
            ReportFailure(error);
            return AdapterResult<PinnedEmulatorSession>.Failure(new(AdapterErrorCodes.Failed,
                "The project's emulator selection could not be read. Check the application log for details."));
        }

        if (expected is not null && pin != expected)
            return AdapterResult<PinnedEmulatorSession>.Failure(new(AdapterErrorCodes.RevisionConflict,
                "The selected emulator bundle changed during the build."));
        if (pin is null)
            return AdapterResult<PinnedEmulatorSession>.Failure(new(AdapterErrorCodes.Unavailable, "Select an emulator bundle for this project."));

        var binding = ResolveBinding(() => _store.Acquire(pin, RuntimeInformation.RuntimeIdentifier, AdapterApi));
        if (!binding.Succeeded)
            return AdapterResult<PinnedEmulatorSession>.Failure(binding.Error);
        var coordinator = new EmulatorSessionCoordinator(activateBinding, _logger);
        return await coordinator.OpenAsync(binding.Value, plan, operationId, actor, token).ConfigureAwait(false);
    }

    internal async Task<SelectionState> SelectAsync(Project project, Pin pin, bool rollback, CancellationToken token)
    {
        pin = Normalize(pin);
        var selection = Selection(project);
        var result = rollback
            ? await selection.RollbackAsync(pin, RuntimeInformation.RuntimeIdentifier, AdapterApi, token).ConfigureAwait(false)
            : await selection.SelectAsync(pin, RuntimeInformation.RuntimeIdentifier, AdapterApi, token).ConfigureAwait(false);
        return ProjectSelection(project.Id, result);
    }

    private SelectionState ProjectSelection(Guid projectId, EmulatorProjectSelectionStore.Snapshot? selection) =>
        new(projectId, selection, selection?.Active is { } pin ? BindingDetails(pin) : null);

    private ProjectBinding BindingDetails(Pin pin)
    {
        var resolved = ResolveBinding(() => _store.Inspect(pin, RuntimeInformation.RuntimeIdentifier, AdapterApi,
            install => new ProjectBinding("ready", install.Manifest.AdapterId, install.Receipt.RuntimeIdentifier,
                AdapterApi.ToString(), VerifiedProfiles(install))));
        return resolved.Succeeded ? resolved.Value : new(resolved.Error.Code);
    }

    private DebuggerProfileReference[] VerifiedProfiles(EmulatorBundleStore.InstalledBundle install)
    {
        var profiles = new List<DebuggerProfileReference>();
        foreach (var (id, asset) in install.Manifest.DebuggerProfiles.OrderBy(static profile => profile.Key, StringComparer.Ordinal))
        {
            var reference = new DebuggerProfileReference(id, asset.SchemaVersion);
            try
            {
                if (install.ReadDebuggerProfile(reference).Succeeded)
                    profiles.Add(reference);
            }
            catch (Exception error) when (RuntimeFailures.CanRecover(error))
            {
                RuntimeFailures.Report(_logger, error, "verify installed debugger profile", LogLevel.Warning);
            }
        }
        return profiles.ToArray();
    }

    private AdapterResult<T> ResolveBinding<T>(Func<T?> resolve) where T : class
    {
        try
        {
            var binding = resolve();
            return binding is null
                ? AdapterResult<T>.Failure(new(AdapterErrorCodes.Unavailable,
                    "The project's pinned emulator bundle is unavailable on this host."))
                : AdapterResult<T>.Success(binding);
        }
        catch (Exception error) when (RuntimeFailures.CanRecover(error))
        {
            ReportFailure(error);
            return AdapterResult<T>.Failure(new(AdapterErrorCodes.Incompatible,
                "The project's pinned emulator binding could not be verified."));
        }
    }

    internal void ReportFailure(Exception error) => RuntimeFailures.Report(_logger, error, "Emulator management operation", LogLevel.Warning);

    internal Task<UnconfirmedLaunchStore.Receipt[]> ReadUnconfirmedLaunchesAsync(Project project, CancellationToken token) =>
        Task.Run(() => _unconfirmed.Read(project.Path, token), token);

    internal async Task<bool> ReserveLaunchAsync(Project project, Pin pin, string preset, Guid operation, CancellationToken token)
    {
        try
        {
            await Task.Run(() => _unconfirmed.Reserve(project.Path, new(operation, pin, preset, DateTimeOffset.UtcNow)), token).ConfigureAwait(false);
            return true;
        }
        catch (Exception error) when (!token.IsCancellationRequested && RuntimeFailures.CanRecover(error))
        {
            ReportFailure(error);
            return false;
        }
    }

    internal async Task ClearLaunchReservationAsync(Project project, Guid operation)
    {
        try { await Task.Run(() => _unconfirmed.ClearReservation(project.Path, operation)).ConfigureAwait(false); }
        catch (Exception error) when (RuntimeFailures.CanRecover(error)) { ReportFailure(error); }
    }

    internal Task RecordUnconfirmedLaunchAsync(Project project, Pin pin, string preset, Guid operation, SessionIdentity identity, string? authority) =>
        Task.Run(() => _unconfirmed.Write(project.Path, new(operation, pin, preset, DateTimeOffset.UtcNow, identity, authority)));

    internal async Task<UnconfirmedLaunchStore.Receipt?> ReconcileLaunchesAsync(Project project, ProjectLaunchPreset preset, CancellationToken token)
    {
        var receipts = await ReadUnconfirmedLaunchesAsync(project, token).ConfigureAwait(false);
        foreach (var receipt in receipts)
        {
            if (receipt.Session is not { } identity || !string.Equals(receipt.PresetId, preset.Id, StringComparison.Ordinal) ||
                !await ConfirmLaunchStoppedAsync(preset.Plan, receipt, identity, token).ConfigureAwait(false))
                return receipt;

            _unconfirmed.Remove(project.Path, receipt.OperationId);
        }
        return null;
    }

    private async Task<bool> ConfirmLaunchStoppedAsync(EmulatorSessionPlan plan, UnconfirmedLaunchStore.Receipt receipt,
        SessionIdentity identity, CancellationToken token)
    {
        var binding = ResolveBinding(() => _store.Acquire(receipt.Pin, RuntimeInformation.RuntimeIdentifier, AdapterApi));
        if (!binding.Succeeded)
            return false;

        try { return await EmulatorSessionCoordinator.ConfirmLaunchStoppedAsync(binding.Value, plan, identity, receipt.Authority, token).ConfigureAwait(false); }
        catch (Exception error) when (!token.IsCancellationRequested && RuntimeFailures.CanRecover(error))
        {
            ReportFailure(error);
            return false;
        }
    }

    private Source SourceFor(string id) => _configuration.Read().SingleOrDefault(item => string.Equals(item.Id, id, StringComparison.Ordinal))
        ?? throw new KeyNotFoundException("The emulator bucket is not configured.");

    private EmulatorProjectSelectionStore Selection(Project project) => new(project.Path, _root, _store);

    private async Task<InstalledState> InstallAsync(Source source, Pin pin, CancellationToken token) =>
        ProjectInstall(await _installer.InstallAsync(source, pin, RuntimeInformation.RuntimeIdentifier, AdapterApi, token).ConfigureAwait(false));

    private static Pin Normalize(Pin pin)
    {
        ArgumentNullException.ThrowIfNull(pin);
        return pin.Normalized();
    }

    private static InstalledState ProjectInstall(EmulatorBundleStore.InstalledBundle installed) =>
        new(installed.Receipt.Pin, installed.Manifest.Name, installed.Manifest.AdapterId,
            installed.Receipt.RuntimeIdentifier, installed.Manifest.AdapterApi.Contains(AdapterApi));

    private static BucketState Project(Source source, EmulatorBucketCatalog.Snapshot? snapshot) =>
        new(source.Id, source.Repository.GetLeftPart(UriPartial.Path), snapshot?.Revision,
            snapshot?.Releases.Select(static release => new ReleaseState(release.Pin, release.Manifest.Name,
                release.Manifest.Description, release.Manifest.AdapterId,
                release.Manifest.Targets.ContainsKey(RuntimeInformation.RuntimeIdentifier) &&
                release.Manifest.AdapterApi.Contains(AdapterApi))).ToArray() ?? []);

    internal sealed record CatalogState(string RuntimeIdentifier, string AdapterApi, BucketState[] Buckets);
    internal sealed record BucketState(string Id, string Repository,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Revision, ReleaseState[] Releases);
    internal sealed record ReleaseState(EmulatorBundleStore.Pin Pin, string Name, string Description, string AdapterId, bool IsCompatible);
    internal sealed record BucketChange(string BucketId);
    internal sealed record InstalledState(Pin Pin, string Name, string AdapterId, string RuntimeIdentifier, bool IsCompatible);
    internal sealed record RemovalState(Pin Pin);
    internal sealed record ProjectBinding(string Status, string? AdapterId = null, string? RuntimeIdentifier = null, string? ContractVersion = null,
        DebuggerProfileReference[]? VerifiedDebuggerProfiles = null);
    internal sealed record SelectionState(Guid RootId,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] EmulatorProjectSelectionStore.Snapshot? Selection,
        ProjectBinding? Binding = null);

    internal sealed class Rejected(string code, string message) : Exception(message)
    {
        internal string Code { get; } = code;
    }
}
