using Dorc.ApiModel;
using Dorc.Runner.Logger;
using LibGit2Sharp;
using Microsoft.Extensions.Logging;
using System.Text.RegularExpressions;

namespace Dorc.TerraformRunner.CodeSources
{
    /// <summary>
    /// Provider for cloning Terraform code from Git repositories (GitHub and Azure DevOps Git)
    /// </summary>
    public class GitCodeSourceProvider : ITerraformCodeSourceProvider
    {
        private readonly IRunnerLogger _logger;

        public TerraformSourceType SourceType => TerraformSourceType.Git;

        public GitCodeSourceProvider(IRunnerLogger logger)
        {
            _logger = logger;
        }

        public Task ProvisionCodeAsync(ScriptGroup scriptGroup, string workingDir, CancellationToken cancellationToken)
            => ProvisionCodeAsync(scriptGroup, workingDir, cancellationToken, null);

        // A catalog release must resolve its tag explicitly, never a branch
        // with the same name, and must still point at its published commit.
        public async Task ProvisionCodeAsync(
            ScriptGroup scriptGroup, string workingDir, CancellationToken cancellationToken, string? expectedCommitSha)
        {
            if (expectedCommitSha is not null && !Regex.IsMatch(expectedCommitSha, @"\A[0-9a-fA-F]{40}\z"))
                throw new InvalidOperationException("Expected Git commit SHA must contain exactly 40 hexadecimal characters.");
            if (string.IsNullOrEmpty(scriptGroup.TerraformGitRepoUrl))
            {
                throw new InvalidOperationException("Git repository URL is not configured.");
            }

            // Validate and sanitize the ref to prevent command injection. It
            // may name a branch, a tag (the catalog pins module versions as
            // git tags, e.g. stock-modules/cosmosdb/v1.0.0), or a commit.
            var gitRef = SanitizeGitParameter(scriptGroup.TerraformGitBranch ?? "main");

            _logger.Information($"Cloning Git repository '{scriptGroup.TerraformGitRepoUrl}' ref '{gitRef}'");

            var isGitHub = IsHost(scriptGroup.TerraformGitRepoUrl, "github.com");
            var isAzureDevOps = IsHost(scriptGroup.TerraformGitRepoUrl, "dev.azure.com")
                || IsHost(scriptGroup.TerraformGitRepoUrl, "visualstudio.com");

            await Task.Run(() =>
            {
                // Clone the whole repo (all branches + tags) rather than
                // passing the ref as CloneOptions.BranchName: BranchName only
                // resolves remote-tracking BRANCHES, so a tag or commit ref
                // makes Clone throw. We then resolve the ref (branch, tag, or
                // commit) and check it out explicitly - a superset of the old
                // branch-only behaviour.
                var cloneOptions = new CloneOptions();
                cloneOptions.FetchOptions.CredentialsProvider = (url, _user, _cred) =>
                    CreateCredentials(scriptGroup, url, isGitHub, isAzureDevOps);
                cloneOptions.FetchOptions.OnProgress = (serverProgressOutput) =>
                {
                    _logger.FileLogger.LogDebug($"Git clone progress: {serverProgressOutput}");
                    return !cancellationToken.IsCancellationRequested;
                };

                try
                {
                    var repoPath = Repository.Clone(scriptGroup.TerraformGitRepoUrl, workingDir, cloneOptions);
                    using var repo = new Repository(repoPath);
                    if (expectedCommitSha is null)
                        CheckoutRef(repo, gitRef);
                    else
                        CheckoutPinnedTag(repo, gitRef, expectedCommitSha);

                    // Record the exact commit the ref resolved to for the
                    // deployment's provenance record. Captured here because
                    // sub-path extraction deletes the .git directory, after
                    // which the revision can no longer be recovered from disk.
                    scriptGroup.TerraformResolvedGitSha = repo.Head.Tip?.Sha;
                    _logger.Information($"Checked out '{gitRef}' at commit {scriptGroup.TerraformResolvedGitSha ?? "(unknown)"}.");
                }
                catch (Exception ex)
                {
                    _logger.FileLogger.LogError(ex, $"Failed to clone Git repository: {ex.Message}");
                    throw new InvalidOperationException($"Failed to clone Git repository: {ex.Message}", ex);
                }
            }, cancellationToken);
        }

        private static void CheckoutPinnedTag(Repository repo, string gitRef, string expectedCommitSha)
        {
            var tagName = gitRef.StartsWith("refs/tags/", StringComparison.Ordinal)
                ? gitRef["refs/tags/".Length..] : gitRef;
            var tag = repo.Tags[tagName]
                ?? throw new InvalidOperationException($"Catalog release tag '{gitRef}' was not found.");
            var commit = tag.PeeledTarget as Commit ?? tag.Target.Peel<Commit>();
            if (commit is null || !string.Equals(commit.Sha, expectedCommitSha, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Catalog release tag '{gitRef}' does not match expected commit '{expectedCommitSha}'.");
            Commands.Checkout(repo, commit);
        }

        // Resolves gitRef against a freshly cloned repo as a branch, tag, or
        // commit (in that order) and checks it out. Non-default branches are
        // remote-tracking after a full clone, so we also try the origin/ prefix.
        private void CheckoutRef(Repository repo, string gitRef)
        {
            // 1. Local branch (typically only the default branch exists locally).
            var localBranch = repo.Branches[gitRef];
            if (localBranch != null)
            {
                Commands.Checkout(repo, localBranch);
                return;
            }

            // 2. Remote-tracking branch.
            var remoteBranch = repo.Branches["origin/" + gitRef];
            if (remoteBranch != null)
            {
                Commands.Checkout(repo, remoteBranch);
                return;
            }

            // 3. Tag -> its target commit (detached HEAD, fine for a build).
            var tag = repo.Tags[gitRef];
            if (tag != null)
            {
                var tagCommit = tag.PeeledTarget as Commit ?? tag.Target.Peel<Commit>();
                if (tagCommit != null)
                {
                    Commands.Checkout(repo, tagCommit);
                    return;
                }
            }

            // 4. Commit SHA / other committish.
            var commit = repo.Lookup(gitRef)?.Peel<Commit>();
            if (commit != null)
            {
                Commands.Checkout(repo, commit);
                return;
            }

            throw new InvalidOperationException(
                $"Could not resolve git ref '{gitRef}' as a branch, tag, or commit in '{repo.Info.WorkingDirectory}'.");
        }

        /// <summary>
        /// Supplies the credential libgit2 asks for - but only for the repository this clone was
        /// asked to perform.
        ///
        /// The url argument was previously ignored, and libgit2 calls this back for every URL it
        /// authenticates against during a clone, redirect targets included. A repository that
        /// redirected elsewhere therefore collected the Terraform PAT or the Entra access token,
        /// neither of which is scoped to a repository, without the redirect ever appearing in
        /// project configuration for anyone to notice.
        ///
        /// The whole origin is compared - scheme, host and port - not just the host. A same-host
        /// redirect from https to http would otherwise carry the credential across a plaintext
        /// connection.
        /// </summary>
        internal UsernamePasswordCredentials CreateCredentials(
            ScriptGroup scriptGroup, string url, bool isGitHub, bool isAzureDevOps)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var requestedUri)
                || !string.Equals(requestedUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Refusing to authenticate to '{url}': HTTPS is required.");
            }

            var requested = OriginOf(url);
            var expected = OriginOf(scriptGroup.TerraformGitRepoUrl);

            if (requested == null || expected == null
                || !string.Equals(requested, expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Refusing to authenticate to '{url}': it is not the configured Terraform repository"
                    + " origin (scheme, host and port). Credentials are supplied only to the repository"
                    + " the deployment names.");
            }

            if (scriptGroup.AllowedTerraformSourceHosts == null || scriptGroup.AllowedTerraformSourceHosts.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Refusing to authenticate to '{url}': no Terraform source host allow-list is configured.");
            }

            var requestedHost = SourceHost.Of(url);
            var isAllowedHost = !string.IsNullOrEmpty(requestedHost)
                && scriptGroup.AllowedTerraformSourceHosts.Any(entry =>
                    !string.IsNullOrWhiteSpace(entry)
                    && string.Equals(requestedHost, entry.Trim().TrimStart('.'), StringComparison.OrdinalIgnoreCase));
            if (!isAllowedHost)
            {
                throw new InvalidOperationException(
                    $"Refusing to authenticate to '{url}': host '{requestedHost ?? "<none>"}' is not in the configured Terraform source host allow-list.");
            }

            // For GitHub and Azure DevOps Git, PAT is used as username with empty password
            // or as password with any username (both work)
            if (!string.IsNullOrEmpty(scriptGroup.TerraformGitPat))
            {
                // Use PAT as password with empty username (standard for GitHub/Azure DevOps)
                return new UsernamePasswordCredentials
                {
                    Username = string.Empty,
                    Password = scriptGroup.TerraformGitPat
                };
            }
            else if (isAzureDevOps && !string.IsNullOrEmpty(scriptGroup.AzureBearerToken))
            {
                // For Azure DevOps with bearer token, use it as PAT
                return new UsernamePasswordCredentials
                {
                    Username = string.Empty,
                    Password = scriptGroup.AzureBearerToken
                };
            }

            throw new InvalidOperationException("No valid credentials found for Git authentication.");
        }

        internal static bool IsHost(string? url, string host) => SourceHost.Is(url, host);

        /// <summary>
        /// The origin - scheme, host and explicit non-default port - or null when the URL names
        /// no host. Default ports are normalised away, so https://host and https://host:443 are
        /// the same origin.
        /// </summary>
        private static string? OriginOf(string? url) => SourceHost.OriginOf(url);

        private string SanitizeGitParameter(string parameter)
        {
            // Only allow alphanumeric characters, hyphens, underscores, forward slashes, and dots
            // This prevents command injection while allowing valid branch names
            if (string.IsNullOrWhiteSpace(parameter))
            {
                return "main";
            }

            var sanitized = Regex.Replace(parameter, @"[^a-zA-Z0-9\-_/\.]", "");

            if (string.IsNullOrEmpty(sanitized))
            {
                throw new InvalidOperationException($"Invalid branch name: '{parameter}'. The sanitized branch name is empty.");
            }

            return sanitized;
        }
    }
}
