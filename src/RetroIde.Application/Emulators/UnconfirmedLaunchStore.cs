using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using RetroIde.Emulation;
using Pin = RetroIde.Application.Emulators.EmulatorBundleStore.Pin;

namespace RetroIde.Application.Emulators;

internal sealed class UnconfirmedLaunchStore(string stateRoot, ILogger logger)
{
    private const int MaximumRecordBytes = 16 * 1024;
    private static readonly ConcurrentDictionary<(string Folder, Guid Operation), Receipt> InMemory = new();
    private const string Primary = "unconfirmed-launches";
    private const string Recovery = "unconfirmed-launches-recovery";

    internal sealed record Receipt(Guid OperationId, SessionIdentity Session, Pin Pin, string PresetId, DateTimeOffset RecordedAtUtc);

    internal void Write(string project, Receipt receipt)
    {
        var primary = ProjectFolder(project, Primary);
        try
        {
            WriteTo(primary, receipt);
        }
        catch (Exception error) when (RuntimeFailures.CanRecover(error))
        {
            LogStorageFailure(error, receipt);
            try { WriteTo(ProjectFolder(project, Recovery), receipt); }
            catch (Exception recoveryError) when (RuntimeFailures.CanRecover(recoveryError))
            {
                InMemory[(primary, receipt.OperationId)] = receipt;
                LogStorageFailure(recoveryError, receipt);
            }
        }
    }

    private void LogStorageFailure(Exception error, Receipt receipt) => logger.LogWarning(error,
        "Could not store launch recovery {OperationId}, adapter {AdapterId}, instance {InstanceId}.",
        receipt.OperationId, receipt.Session.AdapterId, receipt.Session.InstanceId);

    private static void WriteTo(string folder, Receipt receipt)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(receipt, WireJson.Options);
        if (bytes.Length > MaximumRecordBytes)
            throw new InvalidDataException("The unconfirmed launch record exceeds its storage limit.");
        Directory.CreateDirectory(folder);
        var target = Path.Combine(folder, $"{receipt.OperationId:N}.json");
        var pending = Path.Combine(folder, $".{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(pending, target, overwrite: false);
        }
        finally { File.Delete(pending); }
    }

    internal Receipt[] Read(string project, CancellationToken token)
    {
        var primary = ProjectFolder(project, Primary);
        var recovery = ProjectFolder(project, Recovery);
        return ReadFrom(primary, token).Concat(ReadFrom(recovery, token))
            .Concat(InMemory.Where(item => string.Equals(item.Key.Folder, primary, StringComparison.Ordinal)).Select(item => item.Value))
            .DistinctBy(receipt => receipt.OperationId)
            .OrderByDescending(receipt => receipt.RecordedAtUtc).ThenBy(receipt => receipt.OperationId).ToArray();
    }

    internal void Remove(string project, Guid operationId)
    {
        var primary = ProjectFolder(project, Primary);
        foreach (var folder in new[] { primary, ProjectFolder(project, Recovery) })
        {
            if (EmulatorProjectSelectionStore.ExistsAs(folder, directoryExpected: true))
                File.Delete(Path.Combine(folder, $"{operationId:N}.json"));
        }
        InMemory.TryRemove((primary, operationId), out _);
    }

    private static IEnumerable<Receipt> ReadFrom(string folder, CancellationToken token)
    {
        if (!EmulatorProjectSelectionStore.ExistsAs(folder, directoryExpected: true))
            yield break;
        foreach (var path in Directory.EnumerateFiles(folder, "*.json"))
        {
            token.ThrowIfCancellationRequested();
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var operation) ||
                !EmulatorProjectSelectionStore.ExistsAs(path, directoryExpected: false))
                continue;
            using var stream = File.OpenRead(path);
            if (stream.Length > MaximumRecordBytes || JsonSerializer.Deserialize<Receipt>(stream, WireJson.Options) is not { } receipt ||
                receipt.OperationId != operation || receipt.Session.InstanceId == Guid.Empty)
                throw new InvalidDataException("The unconfirmed launch record is invalid.");
            yield return receipt;
        }
    }

    private string ProjectFolder(string project, string name) => Path.Combine(stateRoot, name, BundleFileLock.ProjectKey(project));
}
