using System.Text.Json;
using RetroIde.Emulation;
using Pin = RetroIde.Application.Emulators.EmulatorBundleStore.Pin;

namespace RetroIde.Application.Emulators;

internal sealed class UnconfirmedLaunchStore(string stateRoot)
{
    private const int MaximumRecordBytes = 16 * 1024;

    internal sealed record Receipt(Guid OperationId, SessionIdentity Session, Pin Pin, string PresetId, DateTimeOffset RecordedAtUtc);

    internal void Write(string project, Receipt receipt)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(receipt, WireJson.Options);
        if (bytes.Length > MaximumRecordBytes)
            throw new InvalidDataException("The unconfirmed launch record exceeds its storage limit.");
        var folder = ProjectFolder(project);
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
        var folder = ProjectFolder(project);
        if (!EmulatorProjectSelectionStore.ExistsAs(folder, directoryExpected: true))
            return [];

        var receipts = new List<Receipt>();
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
            receipts.Add(receipt);
        }
        return receipts.OrderByDescending(item => item.RecordedAtUtc).ThenBy(item => item.OperationId).ToArray();
    }

    private string ProjectFolder(string project) =>
        Path.Combine(stateRoot, "unconfirmed-launches", BundleFileLock.ProjectKey(project));
}
