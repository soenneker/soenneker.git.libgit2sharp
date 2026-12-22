using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using LibGit2Sharp;
using Soenneker.Utils.Retry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;
using Soenneker.Extensions.Configuration;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Git.LibGit2Sharp.Abstract;
using Soenneker.Utils.ExecutionContexts;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.Process.Abstract;

namespace Soenneker.Git.LibGit2Sharp;

/// <inheritdoc cref="ILibGit2SharpUtil" />
public sealed class LibGit2SharpUtil : ILibGit2SharpUtil
{
    private static readonly Action<ILogger, string, string, Exception?> _logSwitch =
        LoggerMessage.Define<string, string>(LogLevel.Information, default, "Switching to remote branch from {url} in directory {directory}...");
    private static readonly Action<ILogger, string, string, Exception?> _logClone =
        LoggerMessage.Define<string, string>(LogLevel.Information, default, "Cloning uri ({uri}) into directory ({dir}) ...");
    private static readonly Action<ILogger, string, string, Exception?> _logCloned =
        LoggerMessage.Define<string, string>(LogLevel.Debug, default, "Finished cloning uri ({uri}) into directory ({dir})", new LogDefineOptions { SkipEnabledCheck = true });
    private static readonly Action<ILogger, string, Exception?> _logCommit =
        LoggerMessage.Define<string>(LogLevel.Information, default, "Committing changes in directory ({directory}) ...");
    private static readonly Action<ILogger, string, Exception?> _logAdding =
        LoggerMessage.Define<string>(LogLevel.Debug, default, "Adding file ({file}) to index if it doesn't exist ...", new LogDefineOptions { SkipEnabledCheck = true });
    private static readonly Action<ILogger, string, Exception?> _logScan =
        LoggerMessage.Define<string>(LogLevel.Debug, default, "Getting all git repositories recursively in directory ({directory})...", new LogDefineOptions { SkipEnabledCheck = true });
    private static readonly Action<ILogger, string, Exception?> _logDirtyScan =
        LoggerMessage.Define<string>(LogLevel.Debug, default, "Getting all 'dirty' repositories in directory ({directory})...", new LogDefineOptions { SkipEnabledCheck = true });
    private static readonly Action<ILogger, string, Exception?> _logNoPush =
        LoggerMessage.Define<string>(LogLevel.Information, default, "No changes detected for path ({path}), skipping push", new LogDefineOptions { SkipEnabledCheck = true });
    private static readonly Action<ILogger, string, string, Exception?> _logPull =
        LoggerMessage.Define<string, string>(LogLevel.Information, default, "Pulling from ({url}) in directory ({directory})...");
    private static readonly Action<ILogger, string, string, Exception?> _logFetching =
        LoggerMessage.Define<string, string>(LogLevel.Information, default, "Fetching from {url} in ({directory}) ...", new LogDefineOptions { SkipEnabledCheck = true });
    private static readonly Action<ILogger, string, Exception?> _logNoCommit =
        LoggerMessage.Define<string>(LogLevel.Information, default, "No changes detected to commit for directory ({directory}), skipping");
    private static readonly Action<ILogger, string, string, Exception?> _logPushing =
        LoggerMessage.Define<string, string>(LogLevel.Information, default, "Pushing changes to repo ({url}) in directory ({directory}) ...", new LogDefineOptions { SkipEnabledCheck = true });

    private static readonly string _gitMarker = Path.DirectorySeparatorChar + ".git";
    private readonly IConfiguration _config;
    private readonly ILogger<LibGit2SharpUtil> _logger;
    private readonly IDirectoryUtil _directoryUtil;
    private readonly IProcessUtil _processUtil;

    private readonly Lazy<RetryPolicy> _tooManyRequestsRetryPolicy;

    public LibGit2SharpUtil(IConfiguration config, ILogger<LibGit2SharpUtil> logger, IDirectoryUtil directoryUtil, IProcessUtil processUtil)
    {
        _config = config;
        _logger = logger;
        _directoryUtil = directoryUtil;
        _processUtil = processUtil;

        _tooManyRequestsRetryPolicy = new Lazy<RetryPolicy>(() => new RetryPolicy(5, Backoff.Exponential(TimeSpan.FromSeconds(2)))
        {
            ShouldRetry = static ex => ex is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests },
            OnRetry = retry =>
            {
                _logger.LogWarning("429 detected: slowing our requests...");
                _logger.LogWarning("Retry {retryCount} after {delay} seconds due to: {message}",
                    retry.AttemptNumber + 1, retry.Delay.TotalSeconds, retry.Exception?.Message);
                return default;
            }
        });
    }

    // TODO: Probably should break these 'bulk' operations into a separate class

    public async ValueTask PullAllGitRepositories(string directory, CancellationToken cancellationToken = default)
    {
        List<string> allRepos = await GetAllGitRepositoriesRecursively(directory, cancellationToken).NoSync();

        for (var i = 0; i < allRepos.Count; i++)
        {
            string repo = allRepos[i];
            Pull(repo);
        }
    }

    public async ValueTask FetchAllGitRepositories(string directory, CancellationToken cancellationToken = default)
    {
        List<string> allRepos = await GetAllGitRepositoriesRecursively(directory, cancellationToken).NoSync();

        for (var i = 0; i < allRepos.Count; i++)
        {
            string repo = allRepos[i];
            Fetch(repo);
        }
    }

    public async ValueTask SwitchAllGitRepositoriesToRemoteBranch(string directory, CancellationToken cancellationToken = default)
    {
        List<string> allRepos = await GetAllGitRepositoriesRecursively(directory, cancellationToken).NoSync();

        for (var i = 0; i < allRepos.Count; i++)
        {
            string repo = allRepos[i];
            SwitchToRemoteBranch(repo);
        }
    }

    public async ValueTask CommitAllRepositories(string directory, string commitMessage, CancellationToken cancellationToken = default)
    {
        List<string> allRepos = await GetAllGitRepositoriesRecursively(directory, cancellationToken).NoSync();

        for (var i = 0; i < allRepos.Count; i++)
        {
            string repo = allRepos[i];
            Commit(repo, commitMessage);
        }
    }

    public async ValueTask PushAllRepositories(string directory, string token, CancellationToken cancellationToken = default)
    {
        List<string> allRepos = await GetAllGitRepositoriesRecursively(directory, cancellationToken).NoSync();

        for (var i = 0; i < allRepos.Count; i++)
        {
            string repo = allRepos[i];
            await Push(repo, token, cancellationToken).NoSync();
        }
    }

    public void SwitchToRemoteBranch(string directory)
    {
        try
        {
            using var repo = new Repository(directory);
            Remote? remote = repo.Network.Remotes["origin"];

            _logSwitch(_logger, remote.Url, directory, null);

            const string trackedBranchName = "main";
            Branch mainBranch = repo.Branches[trackedBranchName];
            Commands.Checkout(repo, mainBranch);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Could not switch to the main branch for directory {Directory}", directory);
            throw;
        }
    }

    public bool IsRepositoryDirty(string directory)
    {
        using var repo = new Repository(directory);
        RepositoryStatus status = repo.RetrieveStatus();
        return status.IsDirty;
    }

    public bool IsRepository(string directory)
    {
        return Repository.IsValid(directory);
    }

    public void Clone(string uri, string directory)
    {
        _logClone(_logger, uri, directory, null);

        var token = _config.GetStringStrict("Git:Token");

        var fetchOptions = new FetchOptions
        {
            CredentialsProvider = (_, _, _) => new UsernamePasswordCredentials
            {
                Username = "x-access-token",
                Password = token
            }
        };

        var options = new CloneOptions(fetchOptions);

        try
        {
            Repository.Clone(uri, directory, options);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Could not clone uri ({uri}) into directory ({dir})", uri, directory);
            throw;
        }

        if (_logger.IsEnabled(LogLevel.Debug))
            _logCloned(_logger, uri, directory, null);
    }

    public async ValueTask<string> CloneToTempDirectory(string uri, CancellationToken cancellationToken = default)
    {
        string dir = await _directoryUtil.CreateTempDirectory(cancellationToken).NoSync();

        Clone(uri, dir);

        return dir;
    }

    public async ValueTask RunCommand(string command, string directory, CancellationToken cancellationToken = default)
    {
        _ = await _processUtil.Start("git", directory, command, true, cancellationToken: cancellationToken).NoSync();
    }

    public void Pull(string directory, string? name = null, string? email = null)
    {
        string? url = null;

        name ??= _config.GetStringStrict("Git:Name");
        email ??= _config.GetStringStrict("Git:Email");
        var token = _config.GetStringStrict("Git:Token");

        try
        {
            using var repo = new Repository(directory);
            Remote? remote = repo.Network.Remotes["origin"];

            url = remote.Url;

            _logPull(_logger, url, directory, null);

            MergeResult? mergeResult = Commands.Pull(repo, new Signature(name, email, DateTimeOffset.UtcNow), new PullOptions
            {
                FetchOptions = new FetchOptions
                {
                    CredentialsProvider = (_, _, _) => new UsernamePasswordCredentials
                    {
                        Username = "x-access-token",
                        Password = token
                    }
                },
                MergeOptions = new MergeOptions
                {
                    FailOnConflict = true,
                    CommitOnSuccess = false
                }
            });

            if (mergeResult.Status == MergeStatus.Conflicts)
                _logger.LogError("Conflicted for repo ({url}) in directory ({directory}), cannot merge!", url, directory);
            else
                _logger.LogDebug("Completed pull");
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Could not pull ({url}) in directory ({directory})", url, directory);
            throw;
        }
    }

    public void Commit(string directory, string message, string? name = null, string? email = null)
    {
        name ??= _config.GetStringStrict("Git:Name");
        email ??= _config.GetStringStrict("Git:Email");

        try
        {
            if (!IsRepositoryDirty(directory))
            {
                _logNoCommit(_logger, directory, null);
                return;
            }

            using var repo = new Repository(directory);

            _logCommit(_logger, directory, null);

            var signature = new Signature(name, email, DateTimeOffset.UtcNow);

            // Adds files that are not indexed yet
            Commands.Stage(repo, "*");
            repo.Commit(message, signature, signature);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Could not commit for directory ({dir})", directory);
            throw;
        }
    }

    public async ValueTask Push(string directory, string token, CancellationToken cancellationToken = default)
    {
        try
        {
            using var repo = new Repository(directory);
            Remote? remote = repo.Network.Remotes["origin"];

            if (_logger.IsEnabled(LogLevel.Information))
                _logPushing(_logger, remote.Url, directory, null);

            if (!HasChangesToPush(repo))
            {
                return;
            }

            var options = new PushOptions
            {
                CredentialsProvider = (_, _, _) => new UsernamePasswordCredentials
                {
                    Username = "x-access-token",
                    Password = token
                }
            };

            Branch localMainBranch = repo.Branches["refs/heads/main"];

            // Capture the repo in a local variable to avoid disposal issues
            Repository repoToPush = repo;

            await _tooManyRequestsRetryPolicy.Value.RunAsync(_ =>
            {
                repoToPush.Network.Push(localMainBranch, options);
                return default;
            }, cancellationToken).NoSync();
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Could not push for directory ({dir})", directory);
            throw;
        }
    }

    public void AddIfNotExists(string directory, string relativeFilePath)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
            _logAdding(_logger, relativeFilePath, null);

        try
        {
            using var repo = new Repository(directory);

            if (IsFileInIndex(repo, relativeFilePath))
                return;

            Commands.Stage(repo, relativeFilePath);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Could not add {relativeFilePath} to index", relativeFilePath);
            throw;
        }
    }

    public void Fetch(string directory)
    {
        var token = _config.GetStringStrict("Git:Token");

        var fetchOptions = new FetchOptions
        {
            CredentialsProvider = (_, _, _) => new UsernamePasswordCredentials
            {
                Username = "x-access-token",
                Password = token
            }
        };

        try
        {
            using var repo = new Repository(directory);

            Remote? remote = repo.Network.Remotes["origin"];

            if (_logger.IsEnabled(LogLevel.Information))
                _logFetching(_logger, remote.Url, directory, null);

            IEnumerable<string> refSpecs = remote.FetchRefSpecs.Select(x => x.Specification);

            Commands.Fetch(repo, remote.Name, refSpecs, fetchOptions, "");

            _logger.LogInformation("Completed fetch");
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Could not fetch for directory ({dir})", directory);
            throw;
        }
    }

    public async ValueTask<List<string>> GetAllGitRepositoriesRecursively(string directory, CancellationToken cancellationToken = default)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
            _logScan(_logger, directory, null);

        return await ExecutionContextUtil.RunInlineOrOffload(static state =>
        {
            var (root, token) = ((string, CancellationToken))state;
            var found = new List<string>();
            var pending = new Queue<string>();
            pending.Enqueue(root);

            // Visit in level order. Once a repository is found we never need its descendants.
            while (pending.TryDequeue(out string? parent))
            {
                token.ThrowIfCancellationRequested();
                foreach (string child in Directory.EnumerateDirectories(parent))
                {
                    token.ThrowIfCancellationRequested();
                    if (child.Contains(_gitMarker, StringComparison.Ordinal)) continue;
                    if (Repository.IsValid(child))
                        found.Add(child);
                    else
                        pending.Enqueue(child);
                }
            }
            return found;
        }, (directory, cancellationToken), cancellationToken).NoSync();
    }

    public async ValueTask<List<string>> GetAllDirtyRepositories(string directory, CancellationToken cancellationToken = default)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
            _logDirtyScan(_logger, directory, null);

        List<string> allRepos = await GetAllGitRepositoriesRecursively(directory, cancellationToken).NoSync();

        int count = 0;
        for (int i = 0; i < allRepos.Count; i++)
        {
            string repo = allRepos[i];
            if (IsRepositoryDirty(repo))
                allRepos[count++] = repo;
        }

        allRepos.RemoveRange(count, allRepos.Count - count);
        return allRepos;
    }

    private static bool IsFileInIndex(Repository repo, string relativeFilePath)
    {
        return repo.Index[relativeFilePath]?.Path == relativeFilePath;
    }

    private bool HasChangesToPush(Repository repo)
    {
        Branch localMainBranch = repo.Branches["refs/heads/main"];

        Commit? localHeadCommit = localMainBranch.Tip;

        if (localHeadCommit == null)
        {
            if (_logger.IsEnabled(LogLevel.Information))
                _logNoPush(_logger, repo.Info.Path, null);
            return false;
        }

        Branch remoteMainBranch = repo.Branches["refs/remotes/origin/main"];

        Commit? remoteHeadCommit = remoteMainBranch.Tip;

        if (remoteHeadCommit == null)
        {
            if (_logger.IsEnabled(LogLevel.Information))
                _logNoPush(_logger, repo.Info.Path, null);
            return false;
        }

        if (localHeadCommit.Id == remoteHeadCommit.Id)
        {
            if (_logger.IsEnabled(LogLevel.Information))
                _logNoPush(_logger, repo.Info.Path, null);
            return false;
        }

        return true;
    }

    public async ValueTask CommitAndPush(string directory, string name, string email, string token, string message,
        CancellationToken cancellationToken = default)
    {
        if (!IsRepositoryDirty(directory))
        {
            _logger.LogInformation("No changes to commit.");
            return;
        }

        Commit(directory, message, name, email);
        await Push(directory, token, cancellationToken).NoSync();
    }
}
