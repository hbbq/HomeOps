using System.Diagnostics;
using System.Globalization;
using System.Text;
using HomeOps.Api.History.Baselines;
using HomeOps.Api.Operations;
using HomeOps.Api.Operations.Git;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;
using Xunit;

namespace HomeOps.Api.Tests;

public sealed class GitBaselineReaderTests
{
    private static readonly DateTimeOffset AsOf = new(2026, 12, 18, 14, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task CountsPinnedLocalAndDetachedHistoryOnceAcrossClonesAndUsesHalfOpenWindows()
    {
        using var fixture = new Fixture();
        var repo = await fixture.RepositoryAsync();
        var start = AsOf.AddHours(-1);
        var prior = start.AddDays(-84);
        await Commit(repo, prior);
        await Commit(repo, start.AddDays(-90));
        await Commit(repo, start);
        var detached = Path.Combine(fixture.Root, "detached");
        await Git(repo, "worktree", "add", "--detach", detached, "HEAD");
        await Commit(detached, start.AddMinutes(1));
        await Commit(repo, AsOf);
        await Git(fixture.Workspace, "clone", "--no-local", repo, "duplicate");

        using var reader = fixture.Reader();
        var snapshot = await reader.LoadAsync(AsOf, AsOf, default);

        Assert.Empty(snapshot.Reasons);
        Assert.Equal(AsOf, snapshot.Watermark);
        Assert.Equal(new UsageWindow(2, 0), snapshot.Read(start, AsOf));
        Assert.Equal(new UsageWindow(1, 0), snapshot.Read(prior, prior.AddHours(1)));
        Assert.Equal(new UsageWindow(0, 0), snapshot.Read(start.AddHours(-1), start));

        await Commit(repo, start.AddMinutes(2));
        Assert.Same(snapshot, await reader.LoadAsync(AsOf, AsOf.AddSeconds(1), default));
        var refreshed = await reader.LoadAsync(AsOf, AsOf.AddSeconds(30), default);
        Assert.NotEqual(snapshot.Revision, refreshed.Revision);
        Assert.Equal(new UsageWindow(3, 0), refreshed.Read(start, AsOf));
    }

    [Fact]
    public async Task ShallowHistoryAndMissingRegisteredCheckoutMakeWindowsPartial()
    {
        using var fixture = new Fixture();
        var repo = await fixture.RepositoryAsync();
        await Commit(repo, AsOf.AddHours(-2));
        await Commit(repo, AsOf.AddMinutes(-1));
        await Git(fixture.Workspace, "clone", "--no-local", "--depth=1", repo, "shallow");
        File.WriteAllText(Path.Combine(fixture.Workspace, "repos.json"),
            """{"repos":{"missing":{"github":"example/missing","path":"missing","enabled":true}}}""");

        using var reader = fixture.Reader();
        var snapshot = await reader.LoadAsync(AsOf, AsOf, default);

        Assert.Contains("gitShallowHistory", snapshot.Reasons);
        Assert.Contains("gitRepositoryMissing", snapshot.Reasons);
        Assert.NotNull(snapshot.Read(AsOf.AddHours(-1), AsOf).Exclusion);
    }

    [Fact]
    public async Task CommitQueryLimitMakesWindowsPartial()
    {
        using var fixture = new Fixture();
        var repo = await fixture.RepositoryAsync();
        var import = new StringBuilder();
        var at = AsOf.AddMinutes(-1).ToUnixTimeSeconds();
        for (var index = 0; index < 2501; index++)
        {
            import.Append(CultureInfo.InvariantCulture,
                $"commit refs/heads/main\ncommitter Test <test@example.test> {at} +0000\ndata 7\nfixture\n\n");
        }
        await RunGit(repo, null, ["fast-import", "--quiet"], import.ToString());

        using var reader = fixture.Reader();
        var snapshot = await reader.LoadAsync(AsOf, AsOf, default);

        Assert.Equal("gitQueryLimit", Assert.Single(snapshot.Reasons));
        Assert.Equal("gitQueryLimit", snapshot.Read(AsOf.AddHours(-1), AsOf).Exclusion);
    }

    private static Task Commit(string directory, DateTimeOffset time) =>
        RunGit(directory, time, ["commit", "--allow-empty", "-m", "fixture"]);

    private static Task Git(string directory, params string[] args) => RunGit(directory, null, args);

    private static async Task RunGit(string directory, DateTimeOffset? time, string[] args, string? input = null)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = input is not null,
            RedirectStandardError = true, CreateNoWindow = true
        };
        if (time is { } at)
        {
            var date = at.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
            start.Environment["GIT_AUTHOR_DATE"] = date;
            start.Environment["GIT_COMMITTER_DATE"] = date;
        }
        foreach (var argument in args) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Git fixture could not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (input is not null)
        {
            await process.StandardInput.WriteAsync(input);
            process.StandardInput.Close();
        }
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await error);
        await output;
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(AppContext.BaseDirectory, "git-baseline-" + Guid.NewGuid().ToString("N"));
        public string Workspace => Path.Combine(Root, "workspace");

        public async Task<string> RepositoryAsync()
        {
            var repo = Path.Combine(Workspace, "example");
            Directory.CreateDirectory(repo);
            await Git(repo, "init", "--initial-branch=main");
            await Git(repo, "config", "user.name", "Test");
            await Git(repo, "config", "user.email", "test@example.test");
            return repo;
        }

        public GitBaselineReader Reader() => new(Options.Create(new OperationsOptions
        {
            GitLocal = new() { Enabled = true, WorkspacePath = Workspace, AgentRegistryPath = "repos.json", TimeoutSeconds = 15 }
        }), new GitEnvironment());

        public void Dispose()
        {
            foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
            {
                var attributes = File.GetAttributes(file);
                if (attributes.HasFlag(FileAttributes.ReadOnly)) File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
            }
            Directory.Delete(Root, recursive: true);
        }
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
