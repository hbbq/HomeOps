using System.Diagnostics;
using HomeOps.Api.Operations;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class LocalGitOperationsTests
{
    [Fact]
    public void StatusDistinguishesStagedUnstagedUntrackedAndConflict()
    {
        var status = LocalGitWorktree.ParseStatus(
            "# branch.head work\0# branch.upstream origin/main\0# branch.ab +2 -1\0" +
            "1 MM N... 100644 100644 100644 x y file with spaces.txt\0" +
            "? notes\twith tab.txt\0u UU N... 100644 100644 100644 100644 x y z both.txt\0");
        Assert.True(status.Valid);
        Assert.Equal(2, status.Ahead);
        Assert.Equal(1, status.Behind);
        Assert.Equal("file with spaces.txt", Assert.Single(status.Staged));
        Assert.Equal("file with spaces.txt", Assert.Single(status.Unstaged));
        Assert.Equal("notes\twith tab.txt", Assert.Single(status.Untracked));
        Assert.Equal("both.txt", Assert.Single(status.Conflicts));
        Assert.Equal(new GitDiffSize(10, 1, 1, 2),
            LocalGitWorktree.ParseNumstat("10\t1\tfile with spaces.txt\0-\t-\tabc.png\0"));
    }

    [Fact]
    public void RemoteAndMetadataProjectionRejectsLookalikesAndKeepsOnlyIdentity()
    {
        Assert.Equal("Observation/Example", LocalGitInventory.RepositoryName("https://github.com/Observation/Example.git"));
        Assert.Equal("Observation/Example", LocalGitInventory.RepositoryName("git@github.com:Observation/Example.git"));
        Assert.Equal("Observation/Example", LocalGitInventory.RepositoryName("ssh://git@github.com/Observation/Example.git"));
        Assert.Null(LocalGitInventory.RepositoryName("https://github.com.other.test/Observation/Example.git"));
        Assert.Null(LocalGitInventory.RepositoryName("https://github.com/Observation/Example.git?more=info"));
        Assert.Null(LocalGitInventory.RepositoryName("ssh://git@server.local/Observation/Example.git"));
        Assert.Null(LocalGitInventory.SafeName("branch-with-email@example.test"));
        Assert.Equal("agent/42", LocalGitInventory.PublicBranch("agent/42-detailed-title"));
        Assert.Equal("origin/agent/42", LocalGitInventory.PublicBranch("origin/agent/42-detailed-title"));
        var filters = LocalGitOperationsSource.FilterOverrides("filter.lfs.process\nignored\0filter.lfs.clean\nignored\0");
        Assert.Contains("filter.lfs.process=", filters);
        Assert.Contains("filter.lfs.clean=", filters);
        Assert.Contains("filter.lfs.required=false", filters);
        Assert.DoesNotContain("ignored", string.Join(' ', filters));
    }

    [Fact]
    public async Task LocalCollectionDoesNotModifyIndexesAndDeduplicatesPathsAcrossTrees()
    {
        var stage = Path.Combine(AppContext.BaseDirectory, "git-fixture-" + Guid.NewGuid().ToString("N"));
        var workspace = Path.Combine(stage, "workspace");
        var repo = Path.Combine(workspace, "Example");
        var agentWork = Path.Combine(stage, "AgentWork");
        var linked = Path.Combine(agentWork, "Example-10");
        Directory.CreateDirectory(repo);
        Directory.CreateDirectory(agentWork);
        try
        {
            await Git(repo, "init", "--initial-branch=main");
            await Git(repo, "config", "user.name", "Test");
            await Git(repo, "config", "user.email", "test@example.test");
            await Git(repo, "config", "core.autocrlf", "false");
            await Git(repo, "remote", "add", "origin", "https://github.com/Observation/Example.git");
            File.WriteAllText(Path.Combine(repo, "edited.txt"), "base\n");
            var unchanged = Path.Combine(repo, "unchanged.txt");
            File.WriteAllText(unchanged, "same contents");
            await Git(repo, "add", "edited.txt", "unchanged.txt");
            await Git(repo, "commit", "-m", "fixture");
            await Git(repo, "update-ref", "refs/remotes/origin/main", "HEAD");
            await Git(repo, "symbolic-ref", "refs/remotes/origin/HEAD", "refs/remotes/origin/main");
            await Git(repo, "branch", "--set-upstream-to=origin/main");
            await Git(repo, "worktree", "add", "-b", "feature", linked, "main");

            File.AppendAllText(Path.Combine(repo, "edited.txt"), "staged\n");
            File.WriteAllBytes(Path.Combine(repo, "asset.bin"), [0, 1, 2]);
            await Git(repo, "add", "edited.txt", "asset.bin");
            File.AppendAllText(Path.Combine(repo, "edited.txt"), "unstaged\n");
            File.SetLastWriteTimeUtc(unchanged, DateTime.UtcNow.AddMinutes(1));
            File.AppendAllText(Path.Combine(linked, "edited.txt"), "parallel\n");
            File.WriteAllText(Path.Combine(linked, "notes.txt"), "kept locally");
            var primaryIndex = Path.Combine(repo, ".git", "index");
            var linkedIndex = Path.Combine(repo, ".git", "worktrees", "Example-10", "index");
            var primaryBytes = File.ReadAllBytes(primaryIndex);
            var linkedBytes = File.ReadAllBytes(linkedIndex);
            var primaryTimestamp = File.GetLastWriteTimeUtc(primaryIndex);
            var linkedTimestamp = File.GetLastWriteTimeUtc(linkedIndex);

            var now = new GitTestClock(DateTimeOffset.UtcNow);
            var source = new LocalGitOperationsSource(Options.Create(new OperationsOptions
            {
                GitLocal = new()
                {
                    WorkspacePath = workspace, AgentWorkPath = agentWork, CheckpointPath = "history.json",
                    IntervalSeconds = 90, CommandTimeoutSeconds = 10
                }
            }), new GitEnvironment { ContentRootPath = stage }, now, NullLogger<LocalGitOperationsSource>.Instance);

            var data = Assert.IsType<LocalGitDevelopmentData>((await source.ReadAsync(default)).Data);
            var row = Assert.Single(data.Repositories);
            Assert.Equal(1, data.TodayCommits);
            Assert.Equal(1, data.DirtyRepositories);
            Assert.Equal(2, data.DirtyWorktrees);
            Assert.Equal(3, row.ChangedFiles);
            Assert.Equal(2, row.StagedFiles);
            Assert.Equal(1, row.UnstagedFiles);
            Assert.Equal(1, row.UntrackedFiles);
            Assert.Equal(3, row.TrackedNet?.AddedLines);
            Assert.Equal(1, row.TrackedNet?.BinaryFiles);
            Assert.Equal("remoteHead", row.DefaultBranchEvidence);
            Assert.Equal(1, row.ThirtyDayDefaultCommits);
            Assert.Equal(2, row.Days[^1].AddedLines);
            Assert.Equal(0, row.Ahead);
            Assert.Equal("noUpstream", Assert.Single(row.Worktrees.Where(tree => tree.Kind == "agentController")).UpstreamStatus);
            Assert.Equal("Observation/Example", Assert.Single(source.GitHubTargets).Repository);
            Assert.Single(source.ComparisonEvidence["Observation/Example"].RecentCommits);

            now.At = now.At.AddSeconds(90);
            var warm = Assert.IsType<LocalGitDevelopmentData>((await source.ReadAsync(default)).Data);
            Assert.Equal(row.DirtySince, Assert.Single(warm.Repositories).DirtySince);
            Assert.True(warm.GitCommands < data.GitCommands);
            Assert.Equal(primaryBytes, File.ReadAllBytes(primaryIndex));
            Assert.Equal(linkedBytes, File.ReadAllBytes(linkedIndex));
            Assert.Equal(primaryTimestamp, File.GetLastWriteTimeUtc(primaryIndex));
            Assert.Equal(linkedTimestamp, File.GetLastWriteTimeUtc(linkedIndex));
            // Everything below this point changes only the temporary repository.
            await Git(repo, "reset", "--hard", "HEAD");
            now.At = now.At.AddSeconds(90);
            var stillDirty = Assert.IsType<LocalGitDevelopmentData>((await source.ReadAsync(default)).Data);
            Assert.Equal(row.DirtySince, Assert.Single(stillDirty.Repositories).DirtySince);
            Assert.Equal(1, stillDirty.DirtyWorktrees);

            await Git(linked, "add", "edited.txt");
            await Git(linked, "commit", "-m", "linked fixture");
            await Git(repo, "merge", "--no-ff", "feature", "-m", "merge fixture");
            now.At = now.At.AddSeconds(90);
            var merged = Assert.Single(Assert.IsType<LocalGitDevelopmentData>((await source.ReadAsync(default)).Data).Repositories);
            Assert.Equal(3, merged.TodayCommits);
            Assert.Equal(3, merged.ThirtyDayDefaultCommits);
            Assert.Equal(1, merged.Days[^1].MergeCommits);
            Assert.Equal(3, merged.Days[^1].AddedLines);

            await Git(repo, "reset", "--hard", "origin/main");
            now.At = now.At.AddSeconds(90);
            var rewritten = Assert.Single(Assert.IsType<LocalGitDevelopmentData>((await source.ReadAsync(default)).Data).Repositories);
            Assert.Equal(2, rewritten.TodayCommits);
            Assert.Equal(1, rewritten.ThirtyDayDefaultCommits);
            Assert.Equal(1, rewritten.ThirtyDayOtherCommits);
            Assert.Equal(0, rewritten.Days[^1].MergeCommits);

            Directory.Move(repo, Path.Combine(stage, "moved-repository"));
            now.At = now.At.AddSeconds(90);
            var afterMove = Assert.IsType<LocalGitDevelopmentData>((await source.ReadAsync(default)).Data);
            Assert.Empty(afterMove.Repositories);
            Assert.Null(afterMove.TodayCommits);
            Assert.Empty(source.GitHubTargets);
        }
        finally
        {
            if (Path.GetDirectoryName(stage) == Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))
            {
                foreach (var file in Directory.EnumerateFiles(stage, "*", SearchOption.AllDirectories))
                {
                    var attributes = File.GetAttributes(file);
                    if (attributes.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
                }
                Directory.Delete(stage, recursive: true);
            }
        }
    }

    private static async Task Git(string directory, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true
        };
        foreach (var argument in args) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Git fixture could not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await error);
        await output;
    }

    private sealed class GitTestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset At { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => At;
    }

    private sealed class GitEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "HomeOps.Tests";
        public string EnvironmentName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public string WebRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
