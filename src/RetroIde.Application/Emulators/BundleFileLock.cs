using System.Security.Cryptography;
using System.Text;

namespace RetroIde.Application.Emulators;

internal static class BundleFileLock
{
    internal static Task<FileStream> OpenProjectAsync(string stateRoot, string project, CancellationToken token, string name = "project-locks")
    {
        var locks = Path.Combine(Path.GetFullPath(stateRoot), name);
        Directory.CreateDirectory(locks);
        return OpenExclusiveAsync(Path.Combine(locks, ProjectKey(project) + ".lock"), token);
    }

    internal static string ProjectKey(string project)
    {
        var identity = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project));
        if (OperatingSystem.IsWindows())
            identity = identity.Replace('\\', '/').ToUpperInvariant();
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    internal static bool IsContended(IOException error)
    {
        const int WindowsSharingViolation = unchecked((int)0x80070020);
        const int LinuxWouldBlock = 11;
        return error.HResult == (OperatingSystem.IsWindows() ? WindowsSharingViolation : LinuxWouldBlock);
    }

    internal static async Task<FileStream> OpenExclusiveAsync(string path, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when (IsContended(error))
            {
                await Task.Delay(45, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
