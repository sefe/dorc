using System.Runtime.Versioning;
using System.Security.Claims;
using Dorc.Api.Interfaces;
using Dorc.Api.Model;
using Dorc.ApiModel;
using Dorc.Core;
using Dorc.Core.Interfaces;
using Dorc.Core.VariableResolution;
using Dorc.PersistentData;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Swashbuckle.AspNetCore.Annotations;

namespace Dorc.Api.Controllers
{
    [Authorize]
    [SupportedOSPlatform("windows")]
    [ApiController]
    [Route("[controller]")]
    public class MakeLikeProdController : ControllerBase
    {
        private readonly ILogger _logger;
        private readonly IDeploymentRequestSubmitter _requestSubmitter;
        private readonly IEnvironmentsPersistentSource _environmentsPersistentSource;
        private readonly ISecurityPrivilegesChecker _securityPrivilegesChecker;
        private readonly IEnvBackups _envBackups;
        private readonly IBundledRequestsPersistentSource _bundledRequestsPersistentSource;
        private readonly IVariableResolver _variableResolver;
        private readonly IBundledRequestVariableLoader _bundledRequestVariableLoader;
        private readonly IProjectsPersistentSource _projectsPersistentSource;
        private readonly IClaimsPrincipalReader _claimsPrincipalReader;
        private readonly IRequestsPersistentSource _requestsPersistentSource;
        private readonly IRequestService _requestService;

        public MakeLikeProdController(ILogger<MakeLikeProdController> logger,
            IDeploymentRequestSubmitter requestSubmitter, IEnvironmentsPersistentSource environmentsPersistentSource,
            ISecurityPrivilegesChecker securityPrivilegesChecker, IEnvBackups envBackups,
            IBundledRequestsPersistentSource bundledRequestsPersistentSource,
            [FromKeyedServices("BundledRequestVariableResolver")] IVariableResolver variableResolver,
            IBundledRequestVariableLoader bundledRequestVariableLoader, IProjectsPersistentSource projectsPersistentSource,
            IClaimsPrincipalReader claimsPrincipalReader,
            IRequestsPersistentSource requestsPersistentSource,
            IRequestService requestService)
        {
            _projectsPersistentSource = projectsPersistentSource;
            _bundledRequestVariableLoader = bundledRequestVariableLoader;
            _variableResolver = variableResolver;
            _bundledRequestsPersistentSource = bundledRequestsPersistentSource;
            _envBackups = envBackups;
            _securityPrivilegesChecker = securityPrivilegesChecker;
            _environmentsPersistentSource = environmentsPersistentSource;
            _requestSubmitter = requestSubmitter;
            _logger = logger;
            _claimsPrincipalReader = claimsPrincipalReader;
            _requestsPersistentSource = requestsPersistentSource;
            _requestService = requestService;
        }

        /// <summary>
        /// Get the data backups available for the source environment
        /// </summary>
        /// <param name="projectId"></param>
        /// <returns></returns>
        [HttpGet]
        [Produces(typeof(IEnumerable<string>))]
        [Route("DataBackups")]
        public IActionResult GetDataBackups(int projectId)
        {
            try
            {
                var projectApiModel = _projectsPersistentSource.GetProject(projectId);

                if (projectApiModel == null)
                    return StatusCode(StatusCodes.Status404NotFound, "Project not found");

                if (projectApiModel.SourceDatabase == null)
                    return StatusCode(StatusCodes.Status404NotFound, "Project has no source database set");

                var dataBackups = new List<string> { "Live Snap" };

                dataBackups.AddRange(
                    from object availSnap in _envBackups.GetSnapsOfStatus(
                        projectApiModel.SourceDatabase.ServerName, "Available")
                    select "Staging Snap: " + availSnap);

                return Ok(dataBackups);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "An error occurred while retrieving data backups for project {ProjectId}", projectId);
                return StatusCode(StatusCodes.Status500InternalServerError, e.Message);
            }
        }

        /// <summary>
        /// Get the email address of the user
        /// </summary>
        /// <returns></returns>
        [HttpGet]
        [Produces(typeof(string))]
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(string))]
        [Route("NotifyEmailAddress")]
        public IResult GetNotifyEmailAddress()
        {
            try
            {
                return Results.Ok(GetUserEmail(User));
            }
            catch (Exception e)
            {
                _logger.LogError(e, "An error occurred while retrieving the notify email address");
                return Results.Problem(e.Message, statusCode: StatusCodes.Status500InternalServerError);
            }
        }

        /// <summary>
        /// Make Like Production a target environment
        /// </summary>
        /// <param name="mlpRequest"></param>
        /// <returns></returns>
        [HttpPut]
        public async Task<IActionResult> Put([FromBody] MakeLikeProdRequest mlpRequest, CancellationToken cancellationToken = default)
        {
            try
            {
                if (mlpRequest == null ||
                    string.IsNullOrWhiteSpace(mlpRequest.TargetEnv) ||
                    string.IsNullOrWhiteSpace(mlpRequest.BundleName))
                {
                    return StatusCode(
                        StatusCodes.Status400BadRequest,
                        "TargetEnv and BundleName are required.");
                }

                var targetEnv = _environmentsPersistentSource.GetEnvironment(mlpRequest.TargetEnv);

                if (targetEnv?.EnvironmentIsProd == true)
                    return StatusCode(
                        StatusCodes.Status403Forbidden,
                        $"Bundle Requests cannot be run against production environment '{mlpRequest.TargetEnv}'.");

                if (RequestController.IsEphemeralEnvironmentBlockedForDeployments(targetEnv))
                    return Conflict($"Cannot submit bundle requests to ephemeral environment '{mlpRequest.TargetEnv}' while it is in '{targetEnv!.EphemeralState}' state.");

                if (!_securityPrivilegesChecker.CanModifyEnvironment(User, mlpRequest.TargetEnv) &&
                    !_securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(User, mlpRequest.TargetEnv))
                {
                    var ownerText = !string.IsNullOrWhiteSpace(targetEnv?.Details?.EnvironmentOwner)
                        ? $" (current owner: {targetEnv.Details.EnvironmentOwner})"
                        : string.Empty;
                    return StatusCode(
                        StatusCodes.Status403Forbidden,
                        $"You do not have Write or Owner permission on environment '{mlpRequest.TargetEnv}'{ownerText}. Only an Environment Writer, Owner, or DOrc Admin can queue a Bundle Request.");
                }

                if (targetEnv == null)
                {
                    return StatusCode(
                        StatusCodes.Status404NotFound,
                        $"Environment '{mlpRequest.TargetEnv}' does not exist.");
                }

                var requestsForBundle = _bundledRequestsPersistentSource
                    .GetRequestsForBundle(mlpRequest.BundleName)
                    .OrderBy(br => br.Sequence)
                    .ToList();

                if (IsScriptExpressionValue(mlpRequest.DataBackup) ||
                    IsScriptExpressionValue(mlpRequest.TargetEnv))
                {
                    return BadRequest("Bundle property values cannot contain script expressions ('fn:').");
                }

                _variableResolver.SetPropertyValue("CreatedByUserEmail", this.GetUserEmail(User));
                _variableResolver.SetRequestSuppliedPropertyValue("DataBackup", mlpRequest.DataBackup);
                _variableResolver.SetRequestSuppliedPropertyValue("TargetEnvironmentName", mlpRequest.TargetEnv);

                foreach (var mlpRequestBundleProperty in mlpRequest.BundleProperties ?? Enumerable.Empty<RequestProperty>())
                {
                    if (TerraformDestroyOperationConstants.IsReservedLifecycleProperty(mlpRequestBundleProperty.PropertyName))
                    {
                        return BadRequest($"Property '{mlpRequestBundleProperty.PropertyName}' is reserved for DOrc ephemeral lifecycle management and cannot be supplied by callers.");
                    }

                    if (IsScriptExpressionValue(mlpRequestBundleProperty.PropertyValue))
                    {
                        return BadRequest("Bundle property values cannot contain script expressions ('fn:').");
                    }

                    _variableResolver.SetRequestSuppliedPropertyValue(
                        mlpRequestBundleProperty.PropertyName,
                        mlpRequestBundleProperty.PropertyValue);
                }

                var parsedJobs = new Dictionary<BundledRequestsApiModel, RequestDto>();
                foreach (var req in requestsForBundle.Where(r => r.Type == BundledRequestType.JobRequest))
                {
                    var job = System.Text.Json.JsonSerializer.Deserialize<RequestDto>(req.Request);
                    if (job == null)
                    {
                        return StatusCode(
                            StatusCodes.Status400BadRequest,
                            $"Bundle '{mlpRequest.BundleName}' Sequence {req.Sequence} has an invalid JobRequest payload.");
                    }

                    if (job.RequestProperties != null)
                    {
                        foreach (var variable in job.RequestProperties)
                        {
                            if (TerraformDestroyOperationConstants.IsReservedLifecycleProperty(variable.PropertyName))
                            {
                                return BadRequest($"Property '{variable.PropertyName}' is reserved for DOrc ephemeral lifecycle management and cannot be supplied by callers.");
                            }
                        }
                    }

                    parsedJobs[req] = job;
                }

                var initialRequestIdNotSet = true;
                var allRequestIds = new List<int>();

                foreach (var req in requestsForBundle)
                {
                    var reqIds = new List<int>();

                    switch (req.Type)
                    {
                        case BundledRequestType.JobRequest:
                            var job = parsedJobs[req];

                            job.RequestProperties ??= new List<RequestProperty>();
                            _bundledRequestVariableLoader.SetVariables(job.RequestProperties.ToList());
                            _variableResolver.LoadProperties();
                            List<RequestProperty> variables = new();
                            foreach (var variable in job.RequestProperties)
                            {
                                variables.Add(new RequestProperty
                                {
                                    PropertyName = variable.PropertyName,
                                    PropertyValue = _variableResolver.GetPropertyValue(variable.PropertyName)?.Value?
                                        .ToString() ?? string.Empty
                                });
                            }

                            job.Environment = mlpRequest.TargetEnv;
                            job.RequestProperties = variables;
                            var createdJobRequest = await _requestService.CreateRequestAsync(job, User, cancellationToken);
                            if (createdJobRequest == null || createdJobRequest.Id <= 0)
                            {
                                return StatusCode(
                                    StatusCodes.Status500InternalServerError,
                                    createdJobRequest?.Status ?? $"Failed to create job request for project '{job.Project}'.");
                            }

                            var jobRequestId = createdJobRequest.Id;
                            reqIds.Add(jobRequestId);
                            _logger.LogInformation("Bundle '{BundleName}' Sequence {Sequence}: JobRequest for project '{Project}' created request ID {RequestId}",
                                SanitizeForLog(mlpRequest.BundleName), req.Sequence, SanitizeForLog(job.Project), jobRequestId);
                            break;
                        case BundledRequestType.CopyEnvBuild:
                            var copyEnvBuildRequest = System.Text.Json.JsonSerializer.Deserialize<CopyEnvBuildRequest>(req.Request);
                            if (copyEnvBuildRequest != null)
                            {
                                if (copyEnvBuildRequest.Components != null && copyEnvBuildRequest.Components.Any())
                                {
                                    var copyIds = _requestSubmitter.CopyEnvBuildWithComponentIds(copyEnvBuildRequest.SourceEnvironmentName,
                                        mlpRequest.TargetEnv, copyEnvBuildRequest.ProjectName,
                                        copyEnvBuildRequest.Components.ToArray(), User);
                                    reqIds.AddRange(copyIds);
                                    _logger.LogInformation("Bundle '{BundleName}' Sequence {Sequence}: CopyEnvBuild for project '{Project}' created request IDs [{RequestIds}]",
                                        SanitizeForLog(mlpRequest.BundleName), req.Sequence, SanitizeForLog(copyEnvBuildRequest.ProjectName), string.Join(",", copyIds));
                                }
                                else
                                {
                                    var copyIds = _requestSubmitter.CopyEnvBuildAllComponents(copyEnvBuildRequest.SourceEnvironmentName,
                                        mlpRequest.TargetEnv, copyEnvBuildRequest.ProjectName,
                                        User);
                                    reqIds.AddRange(copyIds);
                                    _logger.LogInformation("Bundle '{BundleName}' Sequence {Sequence}: CopyEnvBuildAllComponents for project '{Project}' created request IDs [{RequestIds}]",
                                        SanitizeForLog(mlpRequest.BundleName), req.Sequence, SanitizeForLog(copyEnvBuildRequest.ProjectName), string.Join(",", copyIds));
                                }
                            }
                            break;
                    }

                    allRequestIds.AddRange(reqIds);

                    if (initialRequestIdNotSet && reqIds.Any())
                    {
                        _variableResolver.SetPropertyValue("StartingRequestId", reqIds.First().ToString());
                        initialRequestIdNotSet = false;
                    }
                }

                if (allRequestIds.Any())
                {
                    var allRequestIdsValue = string.Join(",", allRequestIds);
                    _logger.LogInformation("Bundle '{BundleName}' completed with {Count} total request IDs: [{AllRequestIds}]",
                        SanitizeForLog(mlpRequest.BundleName), allRequestIds.Count, allRequestIdsValue);
                    _variableResolver.SetPropertyValue("AllRequestIds", allRequestIdsValue);

                    // Update any request details that contain unresolved $AllRequestIds$ references
                    ResolveAllRequestIdsInRequests(allRequestIds, allRequestIdsValue);
                }

                return Ok("The requests have been passed to DOrc");
            }
            catch (Exception e)
            {
                _logger.LogError(
                    e,
                    "An error occurred while processing MakeLikeProd request for TargetEnv: {TargetEnv}, BundleName: {BundleName}",
                    SanitizeForLog(mlpRequest?.TargetEnv),
                    SanitizeForLog(mlpRequest?.BundleName));
                return StatusCode(StatusCodes.Status500InternalServerError, e.Message);
            }
        }

        private static bool IsScriptExpressionValue(string? value) =>
            !string.IsNullOrWhiteSpace(value) &&
            value.TrimStart().StartsWith("fn:", StringComparison.OrdinalIgnoreCase);

        private static string SanitizeForLog(string? value) =>
            string.IsNullOrEmpty(value)
                ? string.Empty
                : value.Replace("\r", string.Empty, StringComparison.Ordinal)
                    .Replace("\n", string.Empty, StringComparison.Ordinal);

        private string GetUserEmail(ClaimsPrincipal user)
        {
            return _claimsPrincipalReader.GetUserEmail(user);
        }

        private void ResolveAllRequestIdsInRequests(List<int> requestIds, string allRequestIdsValue)
        {
            const string allRequestIdsPlaceholder = "$AllRequestIds$";
            const string allRequestIdsPropertyName = "AllRequestIds";
            var serializer = new DeploymentRequestDetailSerializer();

            foreach (var requestId in requestIds)
            {
                try
                {
                    var request = _requestsPersistentSource.GetRequest(requestId);
                    if (request?.RequestDetails == null)
                    {
                        continue;
                    }

                    var requestDetail = serializer.Deserialize(request.RequestDetails);
                    var hasChanges = false;

                    // 1. Replace $AllRequestIds$ placeholders in existing property values
                    foreach (var property in requestDetail.Properties)
                    {
                        if (property.Value != null && property.Value.Contains(allRequestIdsPlaceholder))
                        {
                            property.Value = property.Value.Replace(allRequestIdsPlaceholder, allRequestIdsValue);
                            hasChanges = true;
                        }
                    }

                    // 2. Add AllRequestIds as a standalone property (so $AllRequestIds works in PowerShell)
                    if (!requestDetail.Properties.Any(p => p.Name == allRequestIdsPropertyName))
                    {
                        requestDetail.Properties.Add(new PropertyPair(allRequestIdsPropertyName, allRequestIdsValue));
                        hasChanges = true;
                    }

                    if (hasChanges)
                    {
                        var updatedRequestDetails = serializer.Serialize(requestDetail);
                        _requestsPersistentSource.UpdateRequestDetails(requestId, updatedRequestDetails);
                        _logger.LogInformation("Updated request {RequestId} with AllRequestIds: {AllRequestIds}", requestId, allRequestIdsValue);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to resolve AllRequestIds in request {RequestId}", requestId);
                }
            }
        }
    }
}