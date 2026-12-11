namespace PullRequestQuantifier.GitHub.Client.Controllers
{
    using System;
    using System.IO;
    using System.Security.Cryptography;
    using System.Text;
    using System.Threading.Tasks;
    using Microsoft.AspNetCore.Mvc;
    using Microsoft.Extensions.Options;
    using Newtonsoft.Json.Linq;
    using PullRequestQuantifier.Common;
    using PullRequestQuantifier.Common.Azure.ServiceBus;
    using PullRequestQuantifier.Common.Azure.Telemetry;
    using PullRequestQuantifier.GitHub.Common.GitHubClient;
    using PullRequestQuantifier.GitHub.Common.Models;

    [ApiController]
    [Route("[controller]")]
    [Produces("application/json")]
    public class GitHubWebhookController : ControllerBase
    {
        private const string PayloadUrlKeyName = "html_url";
        private const string SignaturePrefix = "sha256=";
        private readonly GitHubAppFlavorSettings gitHubAppFlavorSettings;
        private readonly IAppTelemetry appTelemetry;
        private readonly IEventBus eventBus;

        public GitHubWebhookController(
            IOptions<GitHubAppFlavorSettings> gitHubAppFlavorSettings,
            IAppTelemetry appTelemetry,
            IEventBus eventBus)
        {
            ArgumentCheck.ParameterIsNotNull(gitHubAppFlavorSettings, nameof(gitHubAppFlavorSettings));
            ArgumentCheck.ParameterIsNotNull(appTelemetry, nameof(appTelemetry));

            this.appTelemetry = appTelemetry;
            this.eventBus = eventBus;
            this.gitHubAppFlavorSettings = gitHubAppFlavorSettings.Value;
        }

        [HttpPost]
        [ProducesResponseType(200)]
        [ProducesResponseType(401)]
        public async Task<IActionResult> ProcessWebhook(
            [FromHeader(Name = "X-GitHub-Event")] string eventType,
            [FromHeader(Name = "X-Github-Delivery")] string deliveryId,
            [FromHeader(Name = "X-Hub-Signature-256")] string signature)
        {
            if (string.IsNullOrEmpty(signature))
            {
                appTelemetry.RecordMetric(
                    "GitHubWebhook-SignatureMissing",
                    1,
                    new[] { ("eventType", eventType), ("deliveryId", deliveryId) });
                throw new UnauthorizedAccessException("The X-Hub-Signature-256 header is missing.");
            }

            string content;
            using (var reader = new StreamReader(Request.Body))
            {
                content = await reader.ReadToEndAsync();
            }

            JObject payload = JObject.Parse(content);

            var action = (string)payload["action"];
            var dims = new[]
            {
                ("eventType", eventType),
                ("action", action),
                ("deliveryId", deliveryId)
            };

            var senderHtmlUrl = payload["sender"]?[PayloadUrlKeyName]?.ToString();
            if (string.IsNullOrEmpty(senderHtmlUrl))
            {
                appTelemetry.RecordMetric(
                    "GitHubWebhook-PayloadUrlKeyName missing",
                    1,
                    dims);
                throw new UnauthorizedAccessException($"Payload url key name ({PayloadUrlKeyName}) is missing.");
            }

            // The sender host comes from the (not yet authenticated) payload, so it is only used to pick
            // the webhook secret after it has been matched against the explicitly configured GitHub hosts.
            if (!gitHubAppFlavorSettings.TryGetConfiguredHost(senderHtmlUrl, out var dnsHost) ||
                !gitHubAppFlavorSettings.TryGetAppSettings(dnsHost, out var gitHubAppSettings))
            {
                appTelemetry.RecordMetric(
                    "GitHubWebhook-UnknownHost",
                    1,
                    dims);
                throw new UnauthorizedAccessException("The webhook was sent from an unknown GitHub host.");
            }

            if (!Authenticate(
                signature,
                content,
                gitHubAppSettings.WebhookSecret))
            {
                appTelemetry.RecordMetric(
                    "GitHubWebhook-AuthFailure",
                    1,
                    dims);
                throw new UnauthorizedAccessException("The signature couldn't be authenticated.");
            }

            if (Enum.TryParse(eventType, true, out GitHubEventActions parsedEvent) &&
                Enum.TryParse(action, true, out GitHubEventActions parsedAction) &&
                (parsedEvent & parsedAction) == parsedAction)
            {
                payload["eventType"] = eventType;
                await eventBus.WriteAsync(payload);
            }

            return Ok();
        }

        /// <summary>
        /// Validates the X-Hub-Signature-256 header (HMAC-SHA256 of the request body keyed with the
        /// webhook secret) using a constant-time comparison.
        /// </summary>
        private static bool Authenticate(
            string signature,
            string content,
            string webhookSecret)
        {
            if (string.IsNullOrEmpty(signature) ||
                string.IsNullOrEmpty(webhookSecret) ||
                !signature.StartsWith(SignaturePrefix, StringComparison.Ordinal))
            {
                return false;
            }

            byte[] expectedHash;
            try
            {
                expectedHash = Convert.FromHexString(signature.Substring(SignaturePrefix.Length));
            }
            catch (FormatException)
            {
                return false;
            }

            var actualHash = ComputeHash(content, webhookSecret);
            return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
        }

        private static byte[] ComputeHash(
            string content,
            string webhookSecret)
        {
            var secretBytes = Encoding.UTF8.GetBytes(webhookSecret);
            var contentBytes = Encoding.UTF8.GetBytes(content);

            using var hmacSha256 = new HMACSHA256(secretBytes);
            return hmacSha256.ComputeHash(contentBytes);
        }
    }
}
