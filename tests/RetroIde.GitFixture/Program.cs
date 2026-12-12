using RetroIde.Testing;

namespace RetroIde.GitFixture;

internal static class Program
{
    private static readonly StringComparer Paths =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static async Task<int> Main(string[] args)
    {
        if (args.Length > 1)
        {
            Console.Error.WriteLine("Usage: RetroIde.GitFixture [git-executable]");
            return 2;
        }

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(50));
        using var fixture = await GitWorktreeFixture.CreateAsync(args.SingleOrDefault() ?? "git", limit.Token).ConfigureAwait(false);
        var version = await fixture.GitAsync(fixture.Primary, limit.Token, "--version").ConfigureAwait(false);
        Console.WriteLine(version.Trim());
        await VerifyWorktreesAsync(fixture, limit.Token).ConfigureAwait(false);
        await VerifyDivergenceAndAbortAsync(fixture, limit.Token).ConfigureAwait(false);
        Console.WriteLine("Native Git fixture passed linked-worktree and conflict-recovery checks.");
        return 0;
    }

    private static async Task VerifyWorktreesAsync(GitWorktreeFixture fixture, CancellationToken token)
    {
        var mainContext = await ReadContextAsync(fixture, fixture.Primary, token).ConfigureAwait(false);
        var linkedContext = await ReadContextAsync(fixture, fixture.Linked, token).ConfigureAwait(false);
        Require(Paths.Equals(mainContext.Common, linkedContext.Common) && !Paths.Equals(mainContext.Index, linkedContext.Index),
            "Linked repositories must share their object database and keep separate indexes.");

        var path = GitWorktreeFixture.ChangedPath;
        GitWorktreeFixture.Write(fixture.Primary, path, "staged text\n");
        await fixture.GitAsync(fixture.Primary, token, "--literal-pathspecs", "add", "--", path).ConfigureAwait(false);
        GitWorktreeFixture.Write(fixture.Primary, path, "working text\n");
        GitWorktreeFixture.Write(fixture.Linked, path, "linked text\n");

        var status = await fixture.GitAsync(fixture.Primary, token, "status", "--porcelain=v2", "-z", "--branch").ConfigureAwait(false);
        Require(status.Split('\0').Any(entry => entry.StartsWith("1 MM ", StringComparison.Ordinal) &&
            entry.EndsWith(" " + path, StringComparison.Ordinal)), "Primary status lost the literal Unicode path or index state.");
        var staged = await fixture.GitAsync(fixture.Primary, token, "--literal-pathspecs", "diff", "--cached", "--", path).ConfigureAwait(false);
        var working = await fixture.GitAsync(fixture.Primary, token, "--literal-pathspecs", "diff", "--", path).ConfigureAwait(false);
        var linkedIndex = await fixture.GitAsync(fixture.Linked, token, "--literal-pathspecs", "diff", "--cached", "--", path).ConfigureAwait(false);
        Require(staged.Contains("+staged text", StringComparison.Ordinal) &&
            working.Contains("+working text", StringComparison.Ordinal) && linkedIndex.Length == 0,
            "Staged, working, and linked states were not independently observable.");
        await fixture.GitAsync(fixture.Primary, token, "--literal-pathspecs", "restore", "--source=HEAD", "--staged", "--worktree", "--", path)
            .ConfigureAwait(false);
    }

    private static async Task VerifyDivergenceAndAbortAsync(GitWorktreeFixture fixture, CancellationToken token)
    {
        var path = GitWorktreeFixture.ConflictPath;
        GitWorktreeFixture.Write(fixture.Primary, path, "local change\n");
        GitWorktreeFixture.Write(fixture.Peer, path, "peer change\n");
        await fixture.GitAsync(fixture.Primary, token, "--literal-pathspecs", "commit", "-m", "Local update", "--", path).ConfigureAwait(false);
        await fixture.GitAsync(fixture.Peer, token, "--literal-pathspecs", "commit", "-m", "Peer update", "--", path).ConfigureAwait(false);
        await fixture.GitAsync(fixture.Peer, token, "push", "origin", "main").ConfigureAwait(false);
        await fixture.GitAsync(fixture.Primary, token, "fetch", "origin").ConfigureAwait(false);

        var counts = await fixture.GitAsync(fixture.Primary, token, "rev-list", "--left-right", "--count", "HEAD...origin/main").ConfigureAwait(false);
        Require(string.Equals(counts.Trim(), "1\t1", StringComparison.Ordinal), "The isolated remote did not diverge.");
        var head = await fixture.GitAsync(fixture.Primary, token, "rev-parse", "HEAD").ConfigureAwait(false);
        var failure = await fixture.RunAsync(fixture.Primary, token, "merge", "--no-edit", "origin/main").ConfigureAwait(false);
        Require(failure.ExitCode == 1, "The conflicting merge did not return Git's conflict exit status.");
        var conflicted = await fixture.GitAsync(fixture.Primary, token, "--literal-pathspecs", "ls-files", "--unmerged", "-z", "--", path)
            .ConfigureAwait(false);
        Require(Enumerable.Range(1, 3).All(stage => conflicted.Contains($" {stage}\t{path}\0", StringComparison.Ordinal)),
            "Native Git did not report all three merge stages.");
        await fixture.GitAsync(fixture.Primary, token, "merge", "--abort").ConfigureAwait(false);
        var after = await fixture.GitAsync(fixture.Primary, token, "rev-parse", "HEAD").ConfigureAwait(false);
        var clean = await fixture.GitAsync(fixture.Primary, token, "status", "--porcelain=v2", "-z").ConfigureAwait(false);
        Require(string.Equals(head, after, StringComparison.Ordinal) && clean.Length == 0, "Aborting the merge did not restore the primary checkout.");
        Require(string.Equals(File.ReadAllText(Path.Combine(fixture.Linked, path)), GitWorktreeFixture.SeedConflict, StringComparison.Ordinal) &&
            string.Equals(File.ReadAllText(Path.Combine(fixture.Linked, GitWorktreeFixture.ChangedPath)), "linked text\n", StringComparison.Ordinal),
            "Merge recovery changed files in the linked checkout.");
    }

    private static async Task<(string Common, string Index)> ReadContextAsync(GitWorktreeFixture fixture, string directory, CancellationToken token)
    {
        var output = await fixture.GitAsync(directory, token, "rev-parse", "--path-format=absolute", "--git-common-dir", "--git-path", "index")
            .ConfigureAwait(false);
        var paths = output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Require(paths.Length == 2, "Git did not return both the common directory and index path.");
        return (Path.GetFullPath(paths[0]), Path.GetFullPath(paths[1]));
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
