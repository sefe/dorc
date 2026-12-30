using Dorc.Api.Interfaces;
using Dorc.ApiModel;
using Dorc.Core.Configuration;
using Dorc.Core.Events;
using Dorc.Core.Interfaces;
using Dorc.OpenSearchData.Sources.Interfaces;
using Dorc.PersistentData;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Swashbuckle.AspNetCore.Annotations;

namespace Dorc.Api.Controllers
{
    [Authorize]
    [ApiController]
    [Route("[controller]")]
    public class RequestController : ControllerBase
    {
        private readonly IRequestService _service;
        private readonly ISecurityPrivilegesChecker _apiSecurityService;
        private readonly ILogger _log;
        private readonly IDeployableArtefactResolver _artefactResolver;
        private readonly IRequestsPersistentSource _requestsPersistentSource;
        private readonly IProjectsPersistentSource _projectsPersistentSource;
        private readonly IClaimsPrincipalReader _claimsPrincipalReader;
        private readonly IDeploymentEventsPublisher _deploymentEventsPublisher;
        private readonly IConfigurationSettings _configurationSettings;
        private readonly IEnvironmentsPersistentSource _environmentsPersistentSource;
        private readonly IActiveDirectorySearcher _directorySearcher;
        private readonly IDeploymentLogService _deploymentLogService;

        public RequestController(IRequestService service, ISecurityPrivilegesChecker apiSecurityService, ILogger<RequestController> log,
            IDeployableArtefactResolver artefactResolver, IRequestsPersistentSource requestsPersistentSource,
            IProjectsPersistentSource projectsPersistentSource,
            IClaimsPrincipalReader claimsPrincipalReader,
            IDeploymentEventsPublisher deploymentEventsPublisher,
            IConfigurationSettings configurationSettings,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IDirectorySearcherFactory directorySearcherFactory,
            IDeploymentLogService deploymentLogService
            )
        {
            _projectsPersistentSource = projectsPersistentSource;
            _requestsPersistentSource = requestsPersistentSource;
            _artefactResolver = artefactResolver;
            _service = service;
            _apiSecurityService = apiSecurityService;
            _log = log;
            _claimsPrincipalReader = claimsPrincipalReader;
            _deploymentEventsPublisher = deploymentEventsPublisher;
            _configurationSettings = configurationSettings;
            _environmentsPersistentSource = environmentsPersistentSource;
            _directorySearcher = directorySearcherFactory.GetEntraSearcher();
            _deploymentLogService = deploymentLogService;
        }

        /// <summary>
        /// Gets request status
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(RequestStatusDto))]
        [HttpGet]
        public IActionResult Get(int id)
        {
            try
            {
                var requestStatus = _requestsPersistentSource.GetRequestStatus(id);
                if (requestStatus == null)
                {
                    return NotFound();
                }

                return Ok(requestStatus);
            }
            catch (Exception e)
            {
                _log.LogError(e, "api/Request/:id");
                var result = StatusCode(StatusCodes.Status500InternalServerError, e.Message);
                return result;
            }
        }

        /// <summary>
        /// Gets request status
        /// </summary>
        /// <param name="projectId"></param>
        /// <returns></returns>
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(List<DeployArtefactDto>))]
        [Route("BuildDefinitions")]
        [HttpGet]
        public IActionResult GetBuildDefinitions(int projectId)
        {
            try
            {
                var project = _projectsPersistentSource.GetProject(projectId);

                var deplorableArtifacts = _artefactResolver.GetBuildDefinitions(project);

                if (deplorableArtifacts == null || !deplorableArtifacts.Any())
                {
                    return StatusCode(StatusCodes.Status404NotFound,
                        $"Unable to locate any build definitions for project '{project.ProjectName}' with regex '{project.ArtefactsBuildRegex}'");
                }

                var output = deplorableArtifacts
                    .Select(artifact => new DeployArtefactDto { Id = artifact.Id, Name = artifact.Name }).ToList();

                return Ok(output);
            }
            catch (Exception e)
            {
                _log.LogError(e, "api/Request/BuildDefinitions");
                var unrollException = UnrollException(e);
                var result = StatusCode(StatusCodes.Status500InternalServerError, unrollException);
                return result;
            }
        }

        /// <summary>
        /// Gets request status
        /// </summary>
        /// <param name="projectId"></param>
        /// <param name="environment"></param>
        /// <param name="buildDefinitionName"></param>
        /// <returns></returns>
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(List<DeployArtefactDto>))]
        [Route("Builds")]
        [HttpGet]
        public IActionResult GetBuilds(int projectId, string? environment, string? buildDefinitionName)
        {
            try
            {
                var artifacts =
                    _artefactResolver.GetBuildsAsync(projectId, environment, buildDefinitionName).Result;

                if (artifacts == null)
                {
                    return NotFound();
                }

                var output = artifacts
                    .Select(artifact => new DeployArtefactDto { Id = artifact.Id, Name = artifact.Name }).ToList();

                return Ok(output);
            }
            catch (Exception e)
            {
                _log.LogError(e, "api/Request/Builds");
                var unrollException = UnrollException(e);
                var result = StatusCode(StatusCodes.Status500InternalServerError, unrollException);
                return result;
            }
        }

        private static Exception UnrollException(Exception e)
        {
            return e is AggregateException && e.InnerException != null
                ? UnrollException(e.InnerException)
                : e;
        }

        /// <summary>
        /// Gets request status
        /// </summary>
        /// <param name="projectId"></param>
        /// <param name="parentId"></param>
        /// <returns></returns>`
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(List<DeployComponentDto>))]
        [Route("Components")]
        [HttpGet]
        public IActionResult GetComponents(int projectId, int? parentId = null)
        {
            try
            {
                var comps = parentId == null
                    ? _artefactResolver.GetComponents(projectId)
                    : _artefactResolver.GetComponents(projectId, parentId);

                var projectComponentLookup = (_projectsPersistentSource.GetComponentsForProject(projectId)
                        ?? Array.Empty<ComponentApiModel>())
                    .Where(c => c?.ComponentId != null)
                    .GroupBy(c => c.ComponentId!.Value)
                    .ToDictionary(g => g.Key, g => g.First());

                var output = comps
                    .Select(component =>
                    {
                        projectComponentLookup.TryGetValue(component.Id, out var details);
                        return new DeployComponentDto
                        {
                            Id = component.Id,
                            Name = component.Name,
                            NumOfChildren = component.NumOfChildren,
                            IsEnabled = component.IsEnabled,
                            Description = component.Description,
                            ParentId = component.ParentId,
                            ComponentType = details?.ComponentType ?? ComponentType.PowerShell,
                            TerraformSourceType = details?.TerraformSourceType ?? TerraformSourceType.SharedFolder,
                            ArtifactMode = details != null
                                ? DeploymentPlans.DeploymentArtifactResolver.ResolveComponentArtifactMode(details)
                                : DeploymentArtifactMode.OptionalBuild,
                            TerraformTemplateName = details?.TerraformTemplateName,
                            TerraformTemplateVersion = details?.TerraformTemplateVersion
                        };
                    }).ToList();

                return Ok(output);
            }
            catch (Exception e)
            {
                _log.LogError(e, "api/Request/Components");
                var result = StatusCode(StatusCodes.Status500InternalServerError, e.Message);
                return result;
            }
        }

        /// <summary>
        /// Validates whether a build contains a bundle.json manifest and returns the component names defined in the bundle.
        /// </summary>
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(List<string>))]
        [SwaggerResponse(StatusCodes.Status400BadRequest)]
        [Route("BundleComponents")]
        [HttpGet]
        public async Task<IActionResult> GetBundleComponents(int projectId, string? buildDefinitionName, string? buildUrl)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(buildUrl))
                {
                    return Ok(new List<string>());
                }

                var components = await _artefactResolver
                    .GetBundleComponentsAsync(projectId, buildDefinitionName, buildUrl)
                    .ConfigureAwait(false);

                return Ok(components.ToList());
            }
            catch (InvalidOperationException ex)
            {
                _log.LogWarning(ex, "Bundle validation failed for project {ProjectId}", projectId);
                return BadRequest(ex.Message);
            }
            catch (Exception e)
            {
                _log.LogError(e, "api/Request/BundleComponents");
                var unrollException = UnrollException(e);
                return StatusCode(StatusCodes.Status500InternalServerError, unrollException);
            }
        }

        /// <summary>
        /// Restarts an existing request
        /// </summary>
        /// <param name="requestId"></param>
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(RequestStatusDto))]
        [SwaggerResponse(StatusCodes.Status400BadRequest, Type = typeof(RequestStatusDto))]
        [Route("restart")]
        [HttpPost]
        public IActionResult RestartPost(int requestId)
        {
            try
            {
                var deploymentRequest = _requestsPersistentSource.GetRequestForUser(requestId, User);
                if (deploymentRequest == null)
                {
                    return NotFound($"Request with ID {requestId} not found");
                }

                var canModifyEnv = _apiSecurityService.CanModifyEnvironment(User, deploymentRequest.EnvironmentName);
                string username = _claimsPrincipalReader.GetUserFullDomainName(User);
                if (!canModifyEnv)
                {
                    _log.LogInformation($"Forbidden request to restart {requestId} for {deploymentRequest.EnvironmentName} from {username}");
                    return StatusCode(StatusCodes.Status403Forbidden,
                        $"Forbidden request to {deploymentRequest.EnvironmentName} from {username}");
                }

                var targetEnvironment = _environmentsPersistentSource.GetEnvironment(deploymentRequest.EnvironmentName);
                if (IsEphemeralRequestBlockedForRestartOrResume(targetEnvironment, deploymentRequest.RequestDetails))
                {
                    return Conflict("Cannot submit deployments to an ephemeral environment that is tearing down or torn down.");
                }

                if (deploymentRequest.Status == DeploymentRequestStatus.Restarting.ToString())
                {
                    return StatusCode(StatusCodes.Status200OK,
                        new RequestStatusDto { Id = deploymentRequest.Id, Status = deploymentRequest.Status });
                }

                _requestsPersistentSource.EnsureRequestBackendNotRetired(requestId);

                // Archive the current attempt before restarting
                try
                {
                    _requestsPersistentSource.ArchiveCurrentAttempt(requestId);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Failed to archive attempt for request {RequestId} before restart", requestId);
                }

                // Restore ephemeral lifecycle state before marking Restarting so the Monitor sees the active state
                TryRestoreEphemeralLifecycleStateOnRetry(targetEnvironment, deploymentRequest.RequestDetails);
                _requestsPersistentSource.UpdateRequestStatus(
                    requestId,
                    DeploymentRequestStatus.Restarting,
                    username);

                var updated = _requestsPersistentSource.GetRequestForUser(requestId, User) ?? deploymentRequest;

                // Broadcast restart -> Restarting
                _ = _deploymentEventsPublisher.PublishRequestStatusChangedAsync(
                    new DeploymentRequestEventData(updated))
                    .ContinueWith(t => _log.LogWarning(t.Exception!.InnerException,
                        "fire-and-forget publish failed for requestId={RequestId}", updated.Id),
                        TaskContinuationOptions.OnlyOnFaulted);

                return StatusCode(StatusCodes.Status200OK,
                    new RequestStatusDto { Id = updated.Id, Status = updated.Status.ToString() });
            }
            catch (TerraformBackendRetiredException e)
            {
                return Conflict(e.Message);
            }
            catch (Exception e)
            {
                _log.LogError(e, "api/Request/restart");
                var result = StatusCode(StatusCodes.Status500InternalServerError, e.Message);
                return result;
            }
        }

        /// <summary>
        /// Gets all attempts for a deployment request
        /// </summary>
        /// <param name="requestId"></param>
        /// <returns></returns>
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(IEnumerable<DeploymentRequestAttemptApiModel>))]
        [SwaggerResponse(StatusCodes.Status404NotFound)]
        [Route("{requestId}/attempts")]
        [HttpGet]
        public IActionResult GetAttempts(int requestId)
        {
            try
            {
                var deploymentRequest = _requestsPersistentSource.GetRequestForUser(requestId, User);
                if (deploymentRequest == null)
                {
                    return NotFound($"Request with ID {requestId} not found");
                }

                var attempts = _requestsPersistentSource.GetAttemptsForRequest(requestId);

                // Enrich component results with log snippets from OpenSearch
                foreach (var attempt in attempts)
                {
                    var resultsWithDeploymentResultId = attempt.ComponentResults
                        .Where(r => r.DeploymentResultId.HasValue)
                        .ToList();

                    if (resultsWithDeploymentResultId.Any())
                    {
                        // Create temporary DeploymentResultApiModel objects for the enrichment service
                        var tempResults = resultsWithDeploymentResultId.Select(r => new DeploymentResultApiModel
                        {
                            Id = r.DeploymentResultId!.Value,
                            RequestId = requestId,
                            ComponentName = r.ComponentName
                        }).ToList();

                        _deploymentLogService.EnrichDeploymentResultsWithLogs(tempResults, 3);

                        // Map the enriched logs back to the attempt results
                        foreach (var tempResult in tempResults)
                        {
                            var attemptResult = resultsWithDeploymentResultId
                                .FirstOrDefault(r => r.DeploymentResultId == tempResult.Id);
                            if (attemptResult != null)
                            {
                                attemptResult.Log = tempResult.Log;
                            }
                        }
                    }
                }

                return Ok(attempts);
            }
            catch (Exception e)
            {
                _log.LogError(e, "api/Request/{requestId}/attempts");
                var result = StatusCode(StatusCodes.Status500InternalServerError, e.Message);
                return result;
            }
        }

        /// <summary>
        /// Gets the full log for a component result from a previous attempt, fetched from OpenSearch.
        /// The deploymentResultId is the original DeploymentResult.Id captured at archive time.
        /// OpenSearch retains logs indexed by (requestId, deploymentResultId) even after
        /// DeploymentResult rows are deleted during restart.
        /// </summary>
        /// <param name="requestId">The deployment request ID</param>
        /// <param name="deploymentResultId">The original DeploymentResult.Id stored in the attempt</param>
        /// <returns>Full log text from OpenSearch</returns>
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(string))]
        [SwaggerResponse(StatusCodes.Status404NotFound)]
        [Route("{requestId}/attempts/log")]
        [HttpGet]
        public IActionResult GetAttemptResultLog(int requestId, int deploymentResultId)
        {
            try
            {
                var deploymentRequest = _requestsPersistentSource.GetRequestForUser(requestId, User);
                if (deploymentRequest == null)
                {
                    return NotFound($"Request with ID {requestId} not found");
                }

                var log = _deploymentLogService.GetLogsForSingleResult(requestId, deploymentResultId);

                if (string.IsNullOrEmpty(log))
                {
                    return Ok("No logs found in OpenSearch for this result.");
                }

                return Ok(log);
            }
            catch (Exception e)
            {
                _log.LogError(e, "api/Request/{RequestId}/attempts/log?deploymentResultId={DeploymentResultId}", requestId, deploymentResultId);
                return StatusCode(StatusCodes.Status500InternalServerError, e.Message);
            }
        }


        /// <summary>
        /// Cancel request
        /// </summary>
        /// <param name="requestId"></param>
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(RequestStatusDto))]
        [SwaggerResponse(StatusCodes.Status400BadRequest, Type = typeof(RequestStatusDto))]
        [Route("cancel")]
        [HttpPut]
        public IActionResult CancelPut(int requestId)
        {
            try
            {
                var deploymentRequest = _requestsPersistentSource.GetRequestForUser(requestId, User);
                if (deploymentRequest == null)
                {
                    return NotFound($"Request with ID {requestId} not found");
                }

                var canModifyEnv = _apiSecurityService.CanModifyEnvironment(User, deploymentRequest.EnvironmentName);
                string username = _claimsPrincipalReader.GetUserFullDomainName(User);
                if (!canModifyEnv)
                {
                    _log.LogInformation($"Forbidden request to cancel {requestId} for {deploymentRequest.EnvironmentName} from {username}");
                    return StatusCode(StatusCodes.Status403Forbidden,
                        $"Forbidden request to {deploymentRequest.EnvironmentName} from {username}");
                }

                var cancelledTime = DateTimeOffset.UtcNow;

                if (deploymentRequest.Status == DeploymentRequestStatus.Running.ToString()
                    || deploymentRequest.Status == DeploymentRequestStatus.Requesting.ToString())
                {
                    _requestsPersistentSource.UpdateRequestStatus(requestId, DeploymentRequestStatus.Cancelling, username, cancelledTime);
                }

                if (deploymentRequest.Status == DeploymentRequestStatus.Pending.ToString()
                    || deploymentRequest.Status == DeploymentRequestStatus.Restarting.ToString()
                    || deploymentRequest.Status == DeploymentRequestStatus.Paused.ToString()
                    || deploymentRequest.Status == DeploymentRequestStatus.WaitingConfirmation.ToString()
                    || deploymentRequest.Status == DeploymentRequestStatus.Confirmed.ToString())
                {
                    _requestsPersistentSource.UpdateRequestStatus(requestId, DeploymentRequestStatus.Cancelled, username, cancelledTime);
                }

                var updated = _requestsPersistentSource.GetRequestForUser(requestId, User) ?? deploymentRequest;

                // Broadcast cancel -> Cancelling/Cancelled
                _ = _deploymentEventsPublisher.PublishRequestStatusChangedAsync(
                    new DeploymentRequestEventData(updated))
                    .ContinueWith(t => _log.LogWarning(t.Exception!.InnerException,
                        "fire-and-forget publish failed for requestId={RequestId}", updated.Id),
                        TaskContinuationOptions.OnlyOnFaulted);

                return StatusCode(StatusCodes.Status200OK,
                    new RequestStatusDto { Id = updated.Id, Status = updated.Status.ToString() });
            }
            catch (Exception e)
            {
                _log.LogError(e, "api/Request/cancel");
                var result = StatusCode(StatusCodes.Status500InternalServerError, e.Message);
                return result;
            }
        }

        /// <summary>
        /// Pause a pending request
        /// </summary>
        /// <param name="requestId"></param>
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(RequestStatusDto))]
        [SwaggerResponse(StatusCodes.Status400BadRequest, Type = typeof(string))]
        [SwaggerResponse(StatusCodes.Status403Forbidden, Type = typeof(string))]
        [Route("pause")]
        [HttpPut]
        public IActionResult PausePut(int requestId)
        {
            try
            {
                if (!_configurationSettings.GetPauseDeploymentEnabled())
                {
                    return StatusCode(StatusCodes.Status400BadRequest,
                        "Pause deployment feature is disabled.");
                }

                var deploymentRequest = _requestsPersistentSource.GetRequestForUser(requestId, User);
                if (deploymentRequest == null)
                {
                    return NotFound($"Request with ID {requestId} not found");
                }

                var canModifyEnv = _apiSecurityService.CanModifyEnvironment(User, deploymentRequest.EnvironmentName);
                if (!canModifyEnv)
                {
                    _log.LogInformation($"Forbidden request to pause {requestId} for {deploymentRequest.EnvironmentName}");
                    return StatusCode(StatusCodes.Status403Forbidden,
                        $"Forbidden request to {deploymentRequest.EnvironmentName}");
                }

                // Only Pending requests can be paused
                if (deploymentRequest.Status != DeploymentRequestStatus.Pending.ToString())
                {
                    return StatusCode(StatusCodes.Status400BadRequest,
                        $"Only Pending requests can be paused. Current status: {deploymentRequest.Status}");
                }

                _requestsPersistentSource.UpdateRequestStatus(requestId, DeploymentRequestStatus.Paused);

                var updated = _requestsPersistentSource.GetRequestForUser(requestId, User) ?? deploymentRequest;

                // Broadcast pause -> Paused
                _ = _deploymentEventsPublisher.PublishRequestStatusChangedAsync(
                    new DeploymentRequestEventData(updated))
                    .ContinueWith(t => _log.LogWarning(t.Exception!.InnerException,
                        "fire-and-forget publish failed for requestId={RequestId}", updated.Id),
                        TaskContinuationOptions.OnlyOnFaulted);

                return StatusCode(StatusCodes.Status200OK,
                    new RequestStatusDto { Id = updated.Id, Status = updated.Status.ToString() });
            }
            catch (Exception e)
            {
                _log.LogError(e, "api/Request/pause");
                var result = StatusCode(StatusCodes.Status500InternalServerError, e.Message);
                return result;
            }
        }

        /// <summary>
        /// Resume a paused request
        /// </summary>
        /// <param name="requestId"></param>
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(RequestStatusDto))]
        [SwaggerResponse(StatusCodes.Status400BadRequest, Type = typeof(string))]
        [SwaggerResponse(StatusCodes.Status403Forbidden, Type = typeof(string))]
        [Route("resume")]
        [HttpPut]
        public IActionResult ResumePut(int requestId)
        {
            try
            {
                if (!_configurationSettings.GetPauseDeploymentEnabled())
                {
                    return StatusCode(StatusCodes.Status400BadRequest,
                        "Pause deployment feature is disabled.");
                }

                var deploymentRequest = _requestsPersistentSource.GetRequestForUser(requestId, User);
                if (deploymentRequest == null)
                {
                    return NotFound($"Request with ID {requestId} not found");
                }

                var canModifyEnv = _apiSecurityService.CanModifyEnvironment(User, deploymentRequest.EnvironmentName);
                if (!canModifyEnv)
                {
                    _log.LogInformation($"Forbidden request to resume {requestId} for {deploymentRequest.EnvironmentName}");
                    return StatusCode(StatusCodes.Status403Forbidden,
                        $"Forbidden request to {deploymentRequest.EnvironmentName}");
                }

                var targetEnvironment = _environmentsPersistentSource.GetEnvironment(deploymentRequest.EnvironmentName);
                if (IsEphemeralRequestBlockedForRestartOrResume(targetEnvironment, deploymentRequest.RequestDetails))
                {
                    return Conflict("Cannot submit deployments to an ephemeral environment that is tearing down or torn down.");
                }

                // Only Paused requests can be resumed
                if (deploymentRequest.Status != DeploymentRequestStatus.Paused.ToString())
                {
                    return StatusCode(StatusCodes.Status400BadRequest,
                        $"Only Paused requests can be resumed. Current status: {deploymentRequest.Status}");
                }

                TryRestoreEphemeralLifecycleStateOnRetry(targetEnvironment, deploymentRequest.RequestDetails);
                _requestsPersistentSource.UpdateRequestStatus(requestId, DeploymentRequestStatus.Pending);

                var updated = _requestsPersistentSource.GetRequestForUser(requestId, User) ?? deploymentRequest;

                // Broadcast resume -> Pending
                _ = _deploymentEventsPublisher.PublishRequestStatusChangedAsync(
                    new DeploymentRequestEventData(updated))
                    .ContinueWith(t => _log.LogWarning(t.Exception!.InnerException,
                        "fire-and-forget publish failed for requestId={RequestId}", updated.Id),
                        TaskContinuationOptions.OnlyOnFaulted);

                return StatusCode(StatusCodes.Status200OK,
                    new RequestStatusDto { Id = updated.Id, Status = updated.Status.ToString() });
            }
            catch (Exception e)
            {
                _log.LogError(e, "api/Request/resume");
                var result = StatusCode(StatusCodes.Status500InternalServerError, e.Message);
                return result;
            }
        }

        /// <summary>
        /// Creates new request
        /// </summary>
        /// <param name="requestDto"></param>
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(RequestStatusDto))]
        [SwaggerResponse(StatusCodes.Status400BadRequest, Type = typeof(RequestStatusDto))]
        [SwaggerResponse(StatusCodes.Status403Forbidden, Type = typeof(string))]
        [HttpPost]
        public async Task<IActionResult> Post([FromBody] RequestDto requestDto, CancellationToken cancellationToken = default)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(requestDto.Project))
                {
                    return BadRequest("Project name must be provided.");
                }

                var project = _projectsPersistentSource.GetProject(requestDto.Project);
                if (project == null)
                {
                    return BadRequest($"Project '{requestDto.Project}' does not exist.");
                }

                if (string.IsNullOrWhiteSpace(requestDto.Environment))
                {
                    return BadRequest("Environment name must be provided.");
                }

                if (requestDto.RequestProperties != null)
                {
                    var reservedProperty = requestDto.RequestProperties
                        .FirstOrDefault(p => TerraformDestroyOperationConstants.IsReservedLifecycleProperty(p?.PropertyName));
                    if (reservedProperty != null)
                    {
                        return BadRequest($"Request property '{reservedProperty.PropertyName}' is reserved for internal lifecycle operations.");
                    }
                }

                var environment = _environmentsPersistentSource.GetEnvironment(requestDto.Environment);
                if (environment == null)
                {
                    return BadRequest($"Environment '{requestDto.Environment}' does not exist.");
                }

                if (IsEphemeralEnvironmentBlockedForDeployments(environment))
                {
                    return Conflict($"Cannot submit deployments to ephemeral environment '{environment.EnvironmentName}' while it is in '{environment.EphemeralState}' state.");
                }

                if (environment.IsEphemeral)
                {
                    requestDto.RequestProperties ??= new List<RequestProperty>();
                    requestDto.RequestProperties.Add(new RequestProperty
                    {
                        PropertyName = TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName,
                        PropertyValue = environment.EnvironmentId.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    });
                }

                if (requestDto.Components != null && requestDto.Components.Any())
                {
                    var projectComponents = _projectsPersistentSource.GetComponentsForProject(requestDto.Project)
                        .Select(c => c.ComponentName)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    var invalidComponents = requestDto.Components
                        .Where(c => !projectComponents.Contains(c))
                        .ToList();

                    if (invalidComponents.Any())
                    {
                        return BadRequest(
                            $"The following components do not exist for project '{requestDto.Project}': {string.Join(", ", invalidComponents.Select(c => $"'{c}'"))}.");
                    }
                }

                var canModifyEnv = _apiSecurityService.CanModifyEnvironment(User, requestDto.Environment);
                if (!canModifyEnv)
                {
                    string username = _claimsPrincipalReader.GetUserFullDomainName(User);
                    var sanitizedEnv = requestDto.Environment.Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal);
                    _log.LogInformation("Forbidden request to {Environment}", sanitizedEnv);
                    return StatusCode(StatusCodes.Status403Forbidden,
                            $"Forbidden request to {requestDto.Environment} from {username}");
                }

                // Catalog-only routing. When the deploy form posts an
                // empty BuildUrl with one or more components ticked, decide
                // whether this is a Catalog-only request (all components
                // bound to a manifest) or a mixed/non-Catalog request that
                // is now ill-formed.  enumerates the four (BuildUrl,
                // Components) cases:
                //   (a) Catalog-only + empty BuildUrl  → set sentinel + accept
                //   (b) Catalog-only + non-empty       → existing path
                //   (c) Mixed + non-empty              → existing path
                //   (d) Mixed + empty                  → 400
                // The catalog sentinel is a server-internal marker substituted
                // by ResolveCatalogOnlyRouting after it has verified every
                // component is Catalog-mode. A client must never supply it
                // directly - doing so would otherwise bypass that verification
                // and route unvalidated (possibly mixed / non-Catalog)
                // components straight to CatalogDeployableBuild.
                if (!string.IsNullOrEmpty(requestDto.BuildUrl)
                    && requestDto.BuildUrl.StartsWith(Dorc.Api.Model.BuildDetails.CatalogSentinel, StringComparison.OrdinalIgnoreCase))
                {
                    return BadRequest("BuildUrl must not use the reserved catalog scheme.");
                }

                if (string.IsNullOrEmpty(requestDto.BuildUrl) && requestDto.Components != null && requestDto.Components.Count > 0)
                {
                    var routingResult = ResolveCatalogOnlyRouting(requestDto);
                    if (routingResult is not null) return routingResult;
                }

                // Only verified, artifact-free Catalog requests can omit build
                // metadata. Legacy and artifact-backed requests retain validation.
                if (requestDto.BuildUrl != Dorc.Api.Model.BuildDetails.CatalogSentinel)
                {
                    if (string.IsNullOrWhiteSpace(requestDto.BuildText) && string.IsNullOrWhiteSpace(requestDto.BuildUrl))
                    {
                        return BadRequest("Either BuildText or BuildUrl must be provided.");
                    }

                    if (string.IsNullOrWhiteSpace(requestDto.BuildNum))
                    {
                        return BadRequest("BuildNum must be provided.");
                    }
                }

                try
                {
                    var result = await _service.CreateRequestAsync(requestDto, User, cancellationToken);
                    if (result == null)
                        return BadRequest("Failed to create request");

                    if (result.Id <= 0)
                        return BadRequest(result.Status);

                    _log.LogInformation($"Request {result.Id} created");

                    StoreEnvironmentOwnerEmail(result.Id, requestDto.Environment);

                    return Ok(result);
                }
                catch (Exception e)
                {
                    _log.LogError(e.Message);
                    return BadRequest(e.Message);
                }
            }
            catch (Exception e)
            {
                _log.LogError(e, "api/Request/post");
                var result = StatusCode(StatusCodes.Status500InternalServerError, e.Message);
                return result;
            }
        }

        /// <summary>
        /// resolves the (BuildUrl=empty, Components=non-empty) case.
        /// Resolves each named component strictly within the request's
        /// project (component names are only unique per project - a global
        /// lookup could bind to another project's component, or throw on
        /// cross-project duplicates). If every component is Catalog-mode,
        /// substitutes the Catalog sentinel BuildUrl and returns null
        /// (proceed). If none is Catalog-mode this is a legacy request -
        /// returns null without touching BuildUrl so the pre-catalog
        /// behaviour (RequestService's ArtefactsUrl fallback) is preserved.
        /// Mixed Catalog + non-Catalog, or a Catalog component with a null
        /// manifest binding, returns a 400 IActionResult ready to
        /// short-circuit the controller. Cross-project enumeration safety:
        /// identical 400 status + identical body for "component not found"
        /// and "catalog reference null".
        /// </summary>
        private IActionResult? ResolveCatalogOnlyRouting(RequestDto requestDto)
        {
            const string genericRejection = "One or more components in this request cannot be deployed without a build artifact URL. Either supply a build artifact, or ensure every component is a fully-instantiated Catalog-mode component.";

            var projectComponents = _projectsPersistentSource
                .GetComponentsForProject(requestDto.Project)
                .GroupBy(c => c.ComponentName, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var catalogComponents = new List<ComponentApiModel>();
            var anyNonCatalog = false;
            foreach (var componentName in requestDto.Components)
            {
                // Membership in the project was validated earlier in
                // CreateRequest; a miss here (e.g. concurrent delete) gets
                // the same opaque rejection as a null catalog binding.
                if (!projectComponents.TryGetValue(componentName, out var component))
                {
                    return BadRequest(genericRejection);
                }
                if (component.TerraformSourceType != TerraformSourceType.Catalog)
                {
                    anyNonCatalog = true;
                    continue;
                }
                catalogComponents.Add(component);
            }

            if (catalogComponents.Count == 0)
            {
                // No Catalog components at all: legacy empty-BuildUrl request.
                return null;
            }

            if (anyNonCatalog)
            {
                //  case (d): mixed Catalog + non-Catalog with empty BuildUrl.
                return BadRequest(genericRejection);
            }

            // U-12 / pre-existing-but-null catalog row: per the
            // post-verification intent, an unbindable Catalog component is a
            // controller-time 400 rather than an opaque runner failure later.
            if (catalogComponents.Any(component =>
                    string.IsNullOrEmpty(component.TerraformTemplateName) ||
                    string.IsNullOrEmpty(component.TerraformTemplateVersion)))
            {
                return BadRequest(genericRejection);
            }

            //  case (a): every component is Catalog-mode.
            requestDto.BuildUrl = Dorc.Api.Model.BuildDetails.CatalogSentinel;
            return null;
        }

        private void StoreEnvironmentOwnerEmail(int requestId, string environmentName)
        {
            try
            {
                var environment = _environmentsPersistentSource.GetEnvironment(environmentName);
                if (environment == null)
                {
                    _log.LogWarning("Unable to resolve environment for storing owner email");
                    return;
                }

                var ownerIds = _environmentsPersistentSource.GetEnvironmentOwnerIds(environment.EnvironmentId);
                if (ownerIds.Count == 0)
                {
                    _log.LogWarning("No owners found for environment");
                    return;
                }

                var emails = new List<string>();
                foreach (var ownerId in ownerIds)
                {
                    try
                    {
                        var ownerData = _directorySearcher.GetUserDataById(ownerId);
                        if (!string.IsNullOrEmpty(ownerData?.Email))
                        {
                            emails.Add(ownerData.Email);
                        }
                    }
                    catch (Exception ex)
                    {
                        _log.LogWarning(ex, "Failed to resolve owner email");
                    }
                }

                if (emails.Count > 0)
                {
                    _requestsPersistentSource.UpdateEnvironmentOwnerEmail(requestId, string.Join(";", emails));
                    _log.LogInformation("Stored environment owner email(s) for request {RequestId}", requestId);
                }
                else
                {
                    _log.LogWarning("No email addresses found for environment owners");
                }
            }
            catch (Exception e)
            {
                _log.LogError(e, "Failed to store environment owner email for request {RequestId}", requestId);
            }
        }

        internal static bool IsEphemeralEnvironmentBlockedForDeployments(EnvironmentApiModel? environment)
        {
            return environment is { IsEphemeral: true } &&
                (string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.Provisioning, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.ProvisionFailed, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.Testing, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.TearingDown, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.TornDown, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.TeardownFailed, StringComparison.OrdinalIgnoreCase));
        }

        private void TryRestoreEphemeralLifecycleStateOnRetry(EnvironmentApiModel? environment, string? requestDetailsXml)
        {
            if (environment is not { IsEphemeral: true })
            {
                return;
            }

            var restoredState = string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.ProvisionFailed, StringComparison.OrdinalIgnoreCase)
                ? EphemeralEnvironmentStates.Provisioning
                : string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.ValidationFailed, StringComparison.OrdinalIgnoreCase)
                    ? (Dorc.PersistentData.Sources.RequestsPersistentSource.IsDeferredValidationProvisioningRequestXml(requestDetailsXml)
                        ? EphemeralEnvironmentStates.Provisioning
                        : EphemeralEnvironmentStates.Testing)
                    : null;
            if (restoredState != null)
            {
                _environmentsPersistentSource.TryTransitionEphemeralState(
                    environment.EnvironmentName,
                    new[] { environment.EphemeralState! },
                    restoredState,
                    environment.EnvironmentId);
            }
        }

        private static bool IsEphemeralRequestBlockedForRestartOrResume(
            EnvironmentApiModel? environment,
            string? requestDetailsXml)
        {
            if (environment is not { IsEphemeral: true })
            {
                return false;
            }

            if (string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.TearingDown, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.TornDown, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (Dorc.PersistentData.Sources.RequestsPersistentSource.IsDestroyRequestXml(requestDetailsXml))
            {
                return true;
            }

            var expectedEnvironmentId = Dorc.PersistentData.Sources.RequestsPersistentSource.TryGetExpectedEphemeralEnvironmentId(requestDetailsXml);
            if (expectedEnvironmentId != environment.EnvironmentId)
            {
                return true;
            }

            if (string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.Provisioning, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.ProvisionFailed, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.Testing, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.ValidationFailed, StringComparison.OrdinalIgnoreCase))
            {
                return !Dorc.PersistentData.Sources.RequestsPersistentSource.HasLifecycleTargetStatePropertyXml(requestDetailsXml);
            }

            return false;
        }
    }
}