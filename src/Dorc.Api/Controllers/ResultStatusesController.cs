using Dorc.ApiModel;
using Dorc.OpenSearchData.Sources.Interfaces;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Swashbuckle.AspNetCore.Annotations;

namespace Dorc.Api.Controllers
{
    [Authorize]
    [ApiController]
    [Route("[controller]")]
    public sealed class ResultStatusesController : ControllerBase
    {
        private readonly IRequestsPersistentSource _requestsPersistentSource;
        private readonly IDeploymentLogService _deploymentLogService;

        public ResultStatusesController(IRequestsPersistentSource requestsPersistentSource, IDeploymentLogService deploymentLogService)
        {
            _requestsPersistentSource = requestsPersistentSource;
            _deploymentLogService = deploymentLogService;
        }

        /// <summary>
        /// Gets result statuses with limited logs (preview mode)
        /// </summary>
        /// <param name="requestId">Request ID</param>
        /// <returns>List of deployment results with first 3 log lines each</returns>
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(IEnumerable<DeploymentResultApiModel>))]
        [HttpGet]
        public IActionResult GetComponents(int requestId)
        {
            var request = _requestsPersistentSource.GetRequestForUser(requestId, User);
            if (request == null)
            {
                return Ok(new List<DeploymentResultApiModel>());
            }

            var rawDeploymentResults = _requestsPersistentSource.GetDeploymentResultsForRequest(requestId);
            var deploymentResultModels = rawDeploymentResults as List<DeploymentResultApiModel> ?? rawDeploymentResults.ToList();
            var persistedLogsByResultId = deploymentResultModels.ToDictionary(r => r.Id, r => r.Log);

            _deploymentLogService.EnrichDeploymentResultsWithLogs(deploymentResultModels, 3); // take only first 3 log lines per result

            foreach (var result in deploymentResultModels)
            {
                if (persistedLogsByResultId.TryGetValue(result.Id, out var persistedLog))
                {
                    result.Log = MergeOpenSearchAndPersistedLog(result.Log, persistedLog, previewOnly: true);
                }
            }

            return Ok(deploymentResultModels);
        }

        /// <summary>
        /// Gets full logs for a single deployment result
        /// </summary>
        /// <param name="requestId">Request ID</param>
        /// <param name="resultId">Deployment Result ID</param>
        /// <returns>Full log string for the specified deployment result</returns>
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(string))]
        [SwaggerResponse(StatusCodes.Status404NotFound)]
        [HttpGet("Log")]
        public IActionResult GetLog(int requestId, int resultId)
        {
            var request = _requestsPersistentSource.GetRequestForUser(requestId, User);
            if (request == null)
            {
                return NotFound($"Request with ID {requestId} not found or access denied.");
            }

            var deploymentResult = _requestsPersistentSource.GetDeploymentResults(resultId);
            if (deploymentResult == null || deploymentResult.RequestId != requestId)
            {
                return NotFound($"Deployment result with ID {resultId} not found for request {requestId}.");
            }

            var log = _deploymentLogService.GetLogsForSingleResult(requestId, resultId);
            return Ok(MergeOpenSearchAndPersistedLog(log, deploymentResult.Log, previewOnly: false));
        }

        private static string? MergeOpenSearchAndPersistedLog(string? openSearchLog, string? persistedLog, bool previewOnly)
        {
            const string openSearchUnavailableSentinel = "No logs in the OpenSearch or it is unavailable.";
            bool hasPersisted = !string.IsNullOrWhiteSpace(persistedLog);
            bool hasOpenSearch = !string.IsNullOrWhiteSpace(openSearchLog)
                && (!hasPersisted || !string.Equals(openSearchLog, openSearchUnavailableSentinel, StringComparison.Ordinal));

            if (!hasOpenSearch && hasPersisted)
            {
                return persistedLog;
            }

            if (hasOpenSearch && hasPersisted)
            {
                var suffix = previewOnly ? GetLastNonEmptyLine(persistedLog) : persistedLog;
                if (!string.IsNullOrWhiteSpace(suffix) && !openSearchLog!.Contains(suffix.Trim(), StringComparison.Ordinal))
                {
                    return openSearchLog + System.Environment.NewLine + suffix;
                }
            }

            return openSearchLog;
        }

        private static string? GetLastNonEmptyLine(string? log)
        {
            if (string.IsNullOrWhiteSpace(log))
            {
                return null;
            }

            var lines = log.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                if (!string.IsNullOrWhiteSpace(lines[i]))
                {
                    return lines[i];
                }
            }

            return null;
        }
    }
}
