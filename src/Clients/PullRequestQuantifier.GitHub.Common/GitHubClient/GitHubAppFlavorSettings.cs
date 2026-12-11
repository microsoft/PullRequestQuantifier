namespace PullRequestQuantifier.GitHub.Common.GitHubClient
{
    using System.Collections.Generic;

    public sealed class GitHubAppFlavorSettings
    {
        public Dictionary<string, GitHubAppSettings> GitHubAppsSettings { get; set; }

        public GitHubAppSettings this[string dnsHost] => GitHubAppsSettings[dnsHost];

        /// <summary>
        /// Returns true only when <paramref name="dnsHost"/> is one of the GitHub hosts this
        /// service is explicitly configured for. Use this to validate any host value that is
        /// derived from an untrusted webhook payload before it is used to select secrets,
        /// create clients or build outbound URLs.
        /// </summary>
        public bool TryGetAppSettings(string dnsHost, out GitHubAppSettings appSettings)
        {
            appSettings = null;
            if (string.IsNullOrWhiteSpace(dnsHost) || GitHubAppsSettings == null)
            {
                return false;
            }

            return GitHubAppsSettings.TryGetValue(dnsHost, out appSettings) && appSettings != null;
        }

        /// <summary>
        /// Resolves the host of <paramref name="url"/> and returns it only when it is a configured GitHub host.
        /// </summary>
        public bool TryGetConfiguredHost(string url, out string dnsHost)
        {
            dnsHost = null;
            if (string.IsNullOrWhiteSpace(url) ||
                !System.Uri.TryCreate(url, System.UriKind.Absolute, out var uri) ||
                (uri.Scheme != System.Uri.UriSchemeHttps && uri.Scheme != System.Uri.UriSchemeHttp))
            {
                return false;
            }

            if (!TryGetAppSettings(uri.DnsSafeHost, out _))
            {
                return false;
            }

            dnsHost = uri.DnsSafeHost;
            return true;
        }
    }
}
