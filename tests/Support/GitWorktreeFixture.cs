using System.Diagnostics;
using System.Text;

namespace RetroIde.Testing;

internal sealed class GitWorktreeFixture : IDisposable
{
    internal const string ChangedPath = "src/Café [demo] #1.cs";
    internal const string ConflictPath = "shared source.txt";
    internal const string SeedConflict = "shared base\n";

    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("retro-ide-git-");
    private readonly string _git;
    private readonly string _hooks;

    private GitWorktreeFixture(string git)
    {
        _git = git;
        Primary = _root.CreateSubdirectory("primary checkout").FullName;
        Linked = Path.Combine(_root.FullName, "linked checkout");
        Peer = Path.Combine(_root.FullName, "peer checkout");
        Remote = Path.Combine(_root.FullName, "bare remote.git");
        _hooks = _root.CreateSubdirectory("empty hooks").FullName;
    }

    internal string Primary { get; }
    internal string Linked { get; }
    internal string Peer { get; }
    internal string Remote { get; }

    internal static async Task<GitWorktreeFixture> CreateAsync(string git, CancellationToken token)
    {
        var fixture = new GitWorktreeFixture(git);
        try
        {
            await fixture.InitializeAsync(token).ConfigureAwait(false);
            return fixture;
        }
        catch
        {
            fixture.Dispose();
            throw;
        }
    }

    internal static void Write(string repository, string path, string content)
    {
        var full = Path.Combine(repository, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    internal async Task<string> GitAsync(string repository, CancellationToken token, params string[] arguments)
    {
        var result = await RunAsync(repository, token, arguments).ConfigureAwait(false);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"Git {arguments[0]} returned {result.ExitCode}. {result.Error.Trim()} {result.Output.Trim()}");

        return result.Output;
    }

    internal async Task<GitResult> RunAsync(string repository, CancellationToken token, params string[] arguments)
    {
        var start = new ProcessStartInfo(_git)
        {
            WorkingDirectory = repository,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);

        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_GLOBAL"] = Path.Combine(_root.FullName, "empty fixture config");
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        string[] fixtureOptions =
        [
            "--no-pager", "-c", "user.name=Retro IDE Fixture", "-c", "user.email=fixture@example.invalid",
            "-c", "commit.gpgsign=false", "-c", "core.autocrlf=false", "-c", "protocol.file.allow=always",
            "-c", "core.hooksPath=" + _hooks,
        ];
        foreach (var argument in fixtureOptions.Concat(arguments))
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Git did not start.");
        var stdout = process.StandardOutput.ReadToEndAsync(token);
        var stderr = process.StandardError.ReadToEndAsync(token);
        try
        {
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            return new(process.ExitCode, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await process.WaitForExitAsync(cleanup.Token).ConfigureAwait(false);
            throw;
        }
    }

    private async Task InitializeAsync(CancellationToken token)
    {
        await GitAsync(Primary, token, "init", "--bare", "--initial-branch=main", Remote).ConfigureAwait(false);
        await GitAsync(Primary, token, "init", "--initial-branch=main").ConfigureAwait(false);
        Write(Primary, ChangedPath, "tracked base\n");
        Write(Primary, ConflictPath, SeedConflict);
        await GitAsync(Primary, token, "--literal-pathspecs", "add", "--", ChangedPath, ConflictPath).ConfigureAwait(false);
        await GitAsync(Primary, token, "commit", "-m", "Seed the worktree fixture").ConfigureAwait(false);
        await GitAsync(Primary, token, "remote", "add", "origin", Remote).ConfigureAwait(false);
        await GitAsync(Primary, token, "push", "--set-upstream", "origin", "main").ConfigureAwait(false);
        await GitAsync(Primary, token, "worktree", "add", "-b", "fixture-linked", Linked).ConfigureAwait(false);
        await GitAsync(Primary, token, "clone", "--no-local", Remote, Peer).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (OperatingSystem.IsWindows())
            foreach (var file in _root.EnumerateFiles("*", SearchOption.AllDirectories))
                if (file.IsReadOnly)
                    file.IsReadOnly = false;
        _root.Delete(recursive: true);
    }

    internal readonly record struct GitResult(int ExitCode, string Output, string Error);
}
