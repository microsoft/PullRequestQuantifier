namespace PullRequestQuantifier.Repository.Service.Events
{
    using System;
    using System.Globalization;
    using System.IO;
    using System.IO.Abstractions;
    using System.Linq;
    using System.Text.RegularExpressions;
    using System.Threading.Tasks;
    using CsvHelper;
    using LibGit2Sharp;
    using Microsoft.Extensions.Logging;
    using Microsoft.Extensions.Options;
    using PullRequestQuantifier.Common.Azure.BlobStorage;
    using PullRequestQuantifier.Common.Azure.Telemetry;
    using PullRequestQuantifier.Common.Extensions;
    using PullRequestQuantifier.GitHub.Common.Events;
    using PullRequestQuantifier.GitHub.Common.GitHubClient;
    using PullRequestQuantifier.GitHub.Common.Models;
    using PullRequestQuantifier.Repository.Service.Models;

    public class InstallationEventHandler : IGitHubEventHandler
    {
        // GitHub account logins and repository names only contain ASCII letters, digits, '-', '_' and '.'.
        private static readonly Regex GitHubNameRegex = new Regex(
            "^[A-Za-z0-9._-]{1,100}$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        private readonly IAppTelemetry telemetry;
        private readonly ILogger<InstallationEventHandler> logger;
        private readonly IGitHubClientAdapterFactory gitHubClientAdapterFactory;
        private readonly IFileSystem fileSystem;
        private readonly IBlobStorage blobStorage;
        private readonly GitHubAppFlavorSettings gitHubAppFlavorSettings;

        public InstallationEventHandler(
            IAppTelemetry telemetry,
            ILogger<InstallationEventHandler> logger,
            IGitHubClientAdapterFactory gitHubClientAdapterFactory,
            IFileSystem fileSystem,
            IBlobStorage blobStorage,
            IOptions<GitHubAppFlavorSettings> gitHubAppFlavorSettings)
        {
            this.gitHubAppFlavorSettings = gitHubAppFlavorSettings?.Value
                ?? throw new ArgumentNullException(nameof(gitHubAppFlavorSettings));
            this.telemetry = telemetry;
            this.logger = logger;
            this.gitHubClientAdapterFactory = gitHubClientAdapterFactory;
            this.fileSystem = fileSystem;
            this.blobStorage = blobStorage;
        }

        public GitHubEventActions EventType { get; } = GitHubEventActions.Installation;

        public async Task HandleEvent(string gitHubEvent)
        {
            var payload =
                new Octokit.Internal.SimpleJsonSerializer().Deserialize<InstallationEventPayload>(gitHubEvent);
            if (Enum.TryParse(
                payload.Action,
                true,
                out GitHubEventActions parsedAction) && parsedAction != GitHubEventActions.Created)
            {
                logger.LogInformation("Ignoring installation event with {action} action", payload.Action);
                return;
            }

            logger.LogInformation("Handling installation event for {account}", payload.Installation.Account.Login);
            foreach (var payloadRepository in payload.Repositories)
            {
                if (payloadRepository.Fork)
                {
                    logger.LogInformation(
                        "Ignoring forked repository {account}/{repository}",
                        payload.Installation.Account.Login,
                        payloadRepository.Name);
                    continue;
                }

                var repoDirectory = Guid.NewGuid().ToString();
                var clonePath = fileSystem.Path.Combine(fileSystem.Path.GetTempPath(), repoDirectory);

                try
                {
                    // Host, account and repository name all come from the webhook payload; only use them
                    // to build outbound requests after validating them against configuration / GitHub naming rules,
                    // so the installation token can never be sent to an arbitrary server.
                    if (!gitHubAppFlavorSettings.TryGetConfiguredHost(payload.Installation.HtmlUrl, out var dnsSafeHost))
                    {
                        throw new InvalidOperationException(
                            $"Installation {payload.Installation.Id} does not belong to a configured GitHub host.");
                    }

                    var accountLogin = payload.Installation.Account.Login;
                    var repositoryName = payloadRepository.Name;
                    if (!IsValidGitHubName(accountLogin) || !IsValidGitHubName(repositoryName))
                    {
                        throw new InvalidOperationException(
                            $"Installation {payload.Installation.Id} contains an invalid account or repository name.");
                    }

                    var gitHubClientAdapter =
                        await gitHubClientAdapterFactory.GetGitHubClientAdapterAsync(
                            payload.Installation.Id,
                            dnsSafeHost);
                    var installationToken = gitHubClientAdapter.Credentials.Password;
                    logger.LogInformation(
                        "Cloning repository {account}/{repository}",
                        payload.Installation.Account.Login,
                        payloadRepository.Name);
                    var cloneUri = new UriBuilder(Uri.UriSchemeHttps, dnsSafeHost)
                    {
                        UserName = "x-access-token",
                        Password = installationToken,
                        Path = $"{Uri.EscapeDataString(accountLogin)}/{Uri.EscapeDataString(repositoryName)}.git"
                    }.Uri;
                    Repository.Clone(cloneUri.AbsoluteUri, clonePath);

                    await Tools.QuantifyRepositories.Program.Main(new[] { "-repoPath", clonePath });

                    using var streamReader = new StreamReader(fileSystem.Path.Combine(clonePath, $"{repoDirectory}_QuantifierResults.csv"));
                    using var csv = new CsvReader(streamReader, CultureInfo.InvariantCulture);
                    csv.Context.RegisterClassMap<CommitStatsMap>();
                    var commitStats = csv.GetRecords<CommitStats>();
                    commitStats = commitStats.Select(
                        r =>
                        {
                            r.PartitionKey = $"{payload.Installation.Account.Login}-{payloadRepository.Name}";
                            r.RowKey = r.CommitSha1;
                            return r;
                        }).ToList();
                    var commitStatsMap = commitStats.ToDictionary(c => c.CommitSha1);

                    // get all closed pull requests
                    var closedPrs = await gitHubClientAdapter.GetClosedPullRequestsAsync(payloadRepository.Id);
                    foreach (var pr in closedPrs)
                    {
                        var prLeadTime = pr.MergedAt?.Subtract(pr.CreatedAt);
                        if (prLeadTime != null && commitStatsMap.TryGetValue(pr.MergeCommitSha, out var commitStat))
                        {
                            commitStat.PullRequestLeadTime = (TimeSpan)prLeadTime;
                            commitStat.PullRequestId = pr.Id;
                            commitStat.PullRequestAuthor = pr.User.Login;
                        }
                    }

                    // upload only the commits for which there was a PR
                    var commitStatsToUpload = commitStatsMap.Values.Where(c => c.PullRequestId != 0).ToList();

                    logger.LogInformation(
                        "Calculated {commitCount} commits to upload for {account}/{repository}",
                        commitStatsToUpload.Count,
                        payload.Installation.Account.Login,
                        payloadRepository.Name);
                    await blobStorage.CreateTableAsync(nameof(CommitStats));
                    await blobStorage.InsertOrReplaceTableEntitiesAsync(nameof(CommitStats), commitStatsToUpload);
                }
                catch (Exception e)
                {
                    logger.LogError(
                        e,
                        "Error during processing installation event for {account}/{repository}",
                        payload.Installation.Account.Login,
                        payloadRepository.Name);
                    throw;
                }
                finally
                {
                    fileSystem.DeleteDirectory(clonePath);
                }
            }
        }

        private static bool IsValidGitHubName(string name)
        {
            return !string.IsNullOrEmpty(name) &&
                name != "." &&
                name != ".." &&
                GitHubNameRegex.IsMatch(name);
        }
    }
}
