using System.Text.Json;
using Microsoft.Extensions.Logging;
using RetroIde.Emulation;
using Pin = RetroIde.Application.Emulators.EmulatorBundleStore.Pin;

namespace RetroIde.Application.Emulators;

internal sealed class UnconfirmedLaunchStore(string stateRoot, ILogger logger)
{
    private const int MaximumRecordBytes = 16 * 1024;
    private const string Primary = "unconfirmed-launches";
    private const string Recovery = "unconfirmed-launches-recovery";
    private const string Journal = "unconfirmed-launches-journal";

    internal sealed record Receipt(Guid OperationId, Pin Pin, string PresetId, DateTimeOffset RecordedAtUtc,
        SessionIdentity? Session = null, string? Authority = null);

    internal void Reserve(string project, Receipt receipt) => WriteTo(ProjectFolder(project, Journal), receipt);

    internal void ClearReservation(string project, Guid operationId) => DeleteFrom(ProjectFolder(project, Journal), operationId);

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
                LogStorageFailure(recoveryError, receipt);
                try { WriteTo(ProjectFolder(project, Journal), receipt, overwrite: true); }
                catch (Exception journalError) when (RuntimeFailures.CanRecover(journalError))
                {
                    // The flushed reservation still prevents another launch after restart.
                    LogStorageFailure(journalError, receipt);
                }
            }
        }
    }

    private void LogStorageFailure(Exception error, Receipt receipt) => logger.LogWarning(error,
        "Could not store launch recovery {OperationId}, adapter {AdapterId}, instance {InstanceId}.",
        receipt.OperationId, receipt.Session?.AdapterId, receipt.Session?.InstanceId);

    private static void WriteTo(string folder, Receipt receipt, bool overwrite = false)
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
            File.Move(pending, target, overwrite);
        }
        finally { File.Delete(pending); }
    }

    internal Receipt[] Read(string project, CancellationToken token)
    {
        return ReadFrom(ProjectFolder(project, Primary), token).Concat(ReadFrom(ProjectFolder(project, Recovery), token))
            .Concat(ReadFrom(ProjectFolder(project, Journal), token))
            .DistinctBy(receipt => receipt.OperationId)
            .OrderByDescending(receipt => receipt.RecordedAtUtc).ThenBy(receipt => receipt.OperationId).ToArray();
    }

    internal void Remove(string project, Guid operationId)
    {
        DeleteFrom(ProjectFolder(project, Primary), operationId);
        DeleteFrom(ProjectFolder(project, Recovery), operationId);
        ClearReservation(project, operationId);
    }

    private static void DeleteFrom(string folder, Guid operationId)
    {
        if (EmulatorProjectSelectionStore.ExistsAs(folder, directoryExpected: true))
            File.Delete(Path.Combine(folder, $"{operationId:N}.json"));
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
            if (ReadReceipt(path, operation) is { } receipt)
                yield return receipt;
        }
    }

    private static Receipt? ReadReceipt(string path, Guid operation)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > MaximumRecordBytes || JsonSerializer.Deserialize<Receipt>(stream, WireJson.Options) is not { } receipt ||
                receipt.OperationId != operation || receipt.Session?.InstanceId == Guid.Empty)
                throw new InvalidDataException("The unconfirmed launch record is invalid.");
            return receipt;
        }
        catch (FileNotFoundException) { return null; }
    }

    private string ProjectFolder(string project, string name) => Path.Combine(stateRoot, name, BundleFileLock.ProjectKey(project));
}
