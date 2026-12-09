using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Fallout.Common;
using Fallout.Common.Git;
using Fallout.Solutions;
using Fallout.Common.Tools.Git;
using Fallout.Common.Tools.GitHub;
using NuGet.Versioning;
using Octokit;
using Serilog;

partial class Build
{
    Target CreateRelease => _ => _
        .OnlyWhenDynamic(ShouldCreateRelease)
        .Executes(() =>
        {
            var repository = GitRepository.FromUrl("https://github.com/Maklith/Kitopia");
            var version = AvaloniaProject.GetProperty("Version");
            var currentVersion = NuGetVersion.Parse(version);
            var body = BuildReleaseNotes(repository, currentVersion);

            GitHubClient.Git.Reference.Create(
                repository.GetGitHubOwner(),
                repository.GetGitHubName(),
                new NewReference($"refs/tags/{version}", GitTasks.GitCurrentCommit())).Wait();

            Release = GitHubClient.Repository.Release.Create(
                repository.GetGitHubOwner(),
                repository.GetGitHubName(),
                new NewRelease(version)
                {
                    Name = version,
                    Prerelease = currentVersion.IsPrerelease,
                    Draft = false,
                    Body = body
                }).Result;
        });

    bool ShouldCreateRelease()
    {
        if (!IsRelease)
            throw new InvalidOperationException(
                "GitHubToken is required because every package build must create a new GitHub release.");

        GitHubClient = new GitHubClient(new ProductHeaderValue("Kitopia"))
        {
            Credentials = new Credentials(GitHubToken)
        };
        var repository = GitRepository.FromUrl("https://github.com/Maklith/Kitopia");
        var version = AvaloniaProject.GetProperty("Version");
        var tags = GitHubClient.Repository.GetAllTags(repository.GetGitHubOwner(), repository.GetGitHubName()).Result;
        if (tags.All(tag => tag.Name != version))
            return true;

        Log.Information("Skipping package build because GitHub tag {Version} already exists", version);
        return false;
    }

    string BuildReleaseNotes(GitRepository repository, NuGetVersion currentVersion)
    {
        var owner = repository.GetGitHubOwner();
        var name = repository.GetGitHubName();
        var tags = GitHubClient.Repository.GetAllTags(owner, name).Result;
        if (tags.Count == 0)
            return "无明确更新说明";

        var currentCommit = GitTasks.GitCurrentCommit();
        var previousTag = SelectPreviousReleaseTag(tags, currentVersion);
        var commits = previousTag?.Commit?.Sha is { Length: > 0 } previousCommit
            ? GitHubClient.Repository.Commit.Compare(owner, name, previousCommit, currentCommit).Result.Commits.Reverse()
            : GitHubClient.Repository.Commit.GetAll(
                owner,
                name,
                new CommitRequest { Sha = currentCommit },
                new ApiOptions { PageSize = 100, PageCount = 1 }).Result;

        return FormatReleaseNotes(commits);
    }

    internal static RepositoryTag SelectPreviousReleaseTag(
        IEnumerable<RepositoryTag> tags,
        NuGetVersion currentVersion)
    {
        RepositoryTag bestTag = null;
        NuGetVersion bestVersion = null;

        foreach (var tag in tags)
        {
            if (string.IsNullOrWhiteSpace(tag?.Name) ||
                !NuGetVersion.TryParse(tag.Name.TrimStart('v', 'V'), out var tagVersion))
                continue;

            // Formal releases aggregate changes since the last stable release rather than intermediate prereleases.
            if (!currentVersion.IsPrerelease && tagVersion.IsPrerelease)
                continue;

            if (VersionComparer.VersionRelease.Compare(tagVersion, currentVersion) >= 0)
                continue;

            if (bestVersion is null || VersionComparer.VersionRelease.Compare(tagVersion, bestVersion) > 0)
            {
                bestVersion = tagVersion;
                bestTag = tag;
            }
        }

        return bestTag;
    }

    internal static string FormatReleaseNotes(IEnumerable<GitHubCommit> commits)
    {
        var body = new StringBuilder();
        foreach (var commit in commits)
        {
            var message = commit?.Commit?.Message;
            if (message is { Length: >= 3 } && !message.StartsWith('*'))
                body.AppendLine(message);
        }

        return body.Length == 0 ? "无明确更新说明" : body.ToString();
    }
}
