using System.Globalization;
using System.Security.Claims;
using Dorc.Api.Ephemeral;
using Dorc.Api.Interfaces;
using Dorc.Api.Model;
using Dorc.ApiModel;
using Dorc.Core.Interfaces;
using Dorc.PersistentData;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Dorc.Api.DeploymentPlans
{
    public sealed class DeploymentPlanOutcome<T>
    {
        public int StatusCode { get; }
        public T? Value { get; }
        public string? ErrorMessage { get; }
        public bool IsSuccess => StatusCode >= 200 && StatusCode < 300;

        private DeploymentPlanOutcome(int statusCode, T? value, string? errorMessage)
        {
            StatusCode = statusCode;
            Value = value;
            ErrorMessage = errorMessage;
        }

        public static DeploymentPlanOutcome<T> Ok(T value) => new(StatusCodes.Status200OK, value, null);
        public static DeploymentPlanOutcome<T> BadRequest(string message) => new(StatusCodes.Status400BadRequest, default, message);
        public static DeploymentPlanOutcome<T> Forbidden(string message) => new(StatusCodes.Status403Forbidden, default, message);
        public static DeploymentPlanOutcome<T> NotFound(string message) => new(StatusCodes.Status404NotFound, default, message);
        public static DeploymentPlanOutcome<T> Conflict(string message) => new(StatusCodes.Status409Conflict, default, message);

        public IActionResult ToActionResult(ControllerBase controller)
        {
            if (IsSuccess)
            {
                return controller.Ok(Value);
            }

            return StatusCode switch
            {
                StatusCodes.Status400BadRequest => controller.BadRequest(ErrorMessage),
                StatusCodes.Status403Forbidden => controller.StatusCode(StatusCodes.Status403Forbidden, ErrorMessage),
                StatusCodes.Status404NotFound => controller.NotFound(ErrorMessage),
                StatusCodes.Status409Conflict => controller.Conflict(ErrorMessage),
                _ => controller.StatusCode(StatusCode, ErrorMessage)
            };
        }
    }

    public interface IDeploymentPlanCoordinator
    {
        DeploymentPlanOutcome<ProjectDeploymentCatalogApiModel> GetProjectCatalog(int projectId, ClaimsPrincipal user);
        DeploymentPlanOutcome<DeploymentPlanPreviewApiModel> PreviewPlan(DeploymentPlanRequestApiModel? request, ClaimsPrincipal user);
        Task<DeploymentPlanOutcome<DeploymentPlanResultApiModel>> ExecutePlanAsync(
            DeploymentPlanRequestApiModel? request,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default);
    }

    public sealed class DeploymentPlanCoordinator : IDeploymentPlanCoordinator
    {
        private readonly IProjectsPersistentSource _projectsPersistentSource;
        private readonly IEnvironmentsPersistentSource _environmentsPersistentSource;
        private readonly IBundledRequestsPersistentSource _bundledRequestsPersistentSource;
        private readonly IEphemeralBlueprintStore _blueprintStore;
        private readonly IEphemeralEnvironmentProvisioner _ephemeralProvisioner;
        private readonly IRequestService _requestService;
        private readonly ISecurityPrivilegesChecker _securityPrivilegesChecker;
        private readonly IClaimsPrincipalReader _claimsPrincipalReader;

        public DeploymentPlanCoordinator(
            IProjectsPersistentSource projectsPersistentSource,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IBundledRequestsPersistentSource bundledRequestsPersistentSource,
            IEphemeralBlueprintStore blueprintStore,
            IEphemeralEnvironmentProvisioner ephemeralProvisioner,
            IRequestService requestService,
            ISecurityPrivilegesChecker securityPrivilegesChecker,
            IClaimsPrincipalReader claimsPrincipalReader)
        {
            _projectsPersistentSource = projectsPersistentSource;
            _environmentsPersistentSource = environmentsPersistentSource;
            _bundledRequestsPersistentSource = bundledRequestsPersistentSource;
            _blueprintStore = blueprintStore;
            _ephemeralProvisioner = ephemeralProvisioner;
            _requestService = requestService;
            _securityPrivilegesChecker = securityPrivilegesChecker;
            _claimsPrincipalReader = claimsPrincipalReader;
        }

        public DeploymentPlanOutcome<ProjectDeploymentCatalogApiModel> GetProjectCatalog(
            int projectId,
            ClaimsPrincipal user)
        {
            if (projectId <= 0)
            {
                return DeploymentPlanOutcome<ProjectDeploymentCatalogApiModel>.BadRequest("ProjectId must be positive.");
            }

            var project = _projectsPersistentSource.GetProject(projectId);
            if (project == null)
            {
                return DeploymentPlanOutcome<ProjectDeploymentCatalogApiModel>.NotFound($"Project '{projectId}' does not exist.");
            }

            var components = (_projectsPersistentSource.GetComponentsForProject(projectId) ?? Array.Empty<ComponentApiModel>())
                .Where(c => c != null)
                .ToList();

            var steps = components.Select(DeploymentArtifactResolver.ToStepModel).ToList();
            var enabledComponents = components.Where(c => c.IsEnabled).ToList();
            var profiles = new List<ProjectStackProfileApiModel>();

            if (enabledComponents.Count > 0)
            {
                var fullStackAssessment = DeploymentArtifactResolver.AssessPlan(enabledComponents, hasBuildMetadata: false);
                profiles.Add(new ProjectStackProfileApiModel
                {
                    Id = "full-stack",
                    Name = "Full Stack",
                    Kind = "Stack",
                    Description = "All enabled project components",
                    ComponentNames = enabledComponents.Select(c => c.ComponentName).ToList(),
                    RequiresBuildArtifact = fullStackAssessment.RequiresBuildArtifact
                });
            }

            var bundles = _bundledRequestsPersistentSource.GetBundles(project.ProjectName)
                ?? Array.Empty<BundledRequestsApiModel>();
            foreach (var bundleGroup in bundles
                         .Where(b => !string.IsNullOrWhiteSpace(b.BundleName))
                         .GroupBy(b => b.BundleName, StringComparer.OrdinalIgnoreCase))
            {
                var bundleSteps = bundleGroup.OrderBy(b => b.Sequence).ToList();
                var bundleComponentNames = bundleSteps
                    .Select(b => b.RequestName)
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var matchedComponents = components
                    .Where(c => bundleComponentNames.Contains(c.ComponentName, StringComparer.OrdinalIgnoreCase))
                    .ToList();
                var bundleAssessment = matchedComponents.Count > 0
                    ? DeploymentArtifactResolver.AssessPlan(matchedComponents, hasBuildMetadata: false)
                    : new DeploymentPlanArtifactAssessment(true, DeploymentArtifactMode.Build, null);

                profiles.Add(new ProjectStackProfileApiModel
                {
                    Id = $"bundle:{bundleGroup.Key}",
                    Name = bundleGroup.Key,
                    Kind = "Bundle",
                    Description = $"Project bundle ({bundleSteps.Count} step(s))",
                    ComponentNames = bundleComponentNames,
                    RequiresBuildArtifact = bundleAssessment.RequiresBuildArtifact
                });
            }

            var blueprintsOutcome = _blueprintStore.GetTemplates(projectId, user);
            if (blueprintsOutcome.Kind == EphemeralOutcomeKind.Ok && blueprintsOutcome.Value != null)
            {
                var componentsById = components
                    .Where(c => c.ComponentId.HasValue)
                    .GroupBy(c => c.ComponentId!.Value)
                    .ToDictionary(g => g.Key, g => g.First());

                foreach (var blueprint in blueprintsOutcome.Value)
                {
                    var bpComponents = (blueprint.ProvisionComponentIds ?? Array.Empty<int>())
                        .Where(id => componentsById.ContainsKey(id))
                        .Select(id => componentsById[id])
                        .ToList();
                    var bpAssessment = bpComponents.Count > 0
                        ? DeploymentArtifactResolver.AssessPlan(bpComponents, hasBuildMetadata: false)
                        : new DeploymentPlanArtifactAssessment(false, DeploymentArtifactMode.None, null);

                    profiles.Add(new ProjectStackProfileApiModel
                    {
                        Id = $"ephemeral:{blueprint.Id}",
                        Name = blueprint.Name,
                        Kind = "EphemeralPolicy",
                        Description = blueprint.Description,
                        ComponentNames = bpComponents.Select(c => c.ComponentName).ToList(),
                        RequiresBuildArtifact = bpAssessment.RequiresBuildArtifact,
                        EphemeralBlueprintId = blueprint.Id,
                        BaseEnvironmentName = blueprint.BaseEnvironmentName,
                        DefaultTierName = blueprint.DefaultTier,
                        DefaultTtlHours = Math.Max(1, (int)Math.Ceiling(blueprint.DefaultTtlMinutes / 60.0))
                    });
                }
            }

            return DeploymentPlanOutcome<ProjectDeploymentCatalogApiModel>.Ok(new ProjectDeploymentCatalogApiModel
            {
                ProjectId = project.ProjectId,
                ProjectName = project.ProjectName,
                Steps = steps,
                Profiles = profiles
            });
        }

        public DeploymentPlanOutcome<DeploymentPlanPreviewApiModel> PreviewPlan(
            DeploymentPlanRequestApiModel? request,
            ClaimsPrincipal user)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Project))
            {
                return DeploymentPlanOutcome<DeploymentPlanPreviewApiModel>.BadRequest("Project name must be provided.");
            }

            var project = _projectsPersistentSource.GetProject(request.Project);
            if (project == null)
            {
                return DeploymentPlanOutcome<DeploymentPlanPreviewApiModel>.NotFound($"Project '{request.Project}' does not exist.");
            }

            var projectComponents = (_projectsPersistentSource.GetComponentsForProject(request.Project) ?? Array.Empty<ComponentApiModel>())
                .Where(c => c != null)
                .ToList();

            var selectedComponents = ResolveSelectedComponents(request, projectComponents, user, out var selectionError);
            if (selectionError != null)
            {
                return DeploymentPlanOutcome<DeploymentPlanPreviewApiModel>.BadRequest(selectionError);
            }

            var hasBuildMetadata = HasBuildMetadata(request);
            var assessment = DeploymentArtifactResolver.AssessPlan(selectedComponents, hasBuildMetadata);

            var targetSummary = request.TargetMode == DeploymentTargetMode.NewEphemeralEnvironment
                ? $"New ephemeral environment (tier: {request.TierName ?? "ephemeral"})"
                : $"Existing environment: {request.Environment ?? "(unselected)"}";

            return DeploymentPlanOutcome<DeploymentPlanPreviewApiModel>.Ok(new DeploymentPlanPreviewApiModel
            {
                Project = project.ProjectName,
                TargetMode = request.TargetMode,
                TargetSummary = targetSummary,
                RequiresBuildArtifact = assessment.RequiresBuildArtifact,
                EffectiveArtifactMode = assessment.EffectiveArtifactMode,
                Steps = selectedComponents.Select(DeploymentArtifactResolver.ToStepModel).ToList()
            });
        }

        public async Task<DeploymentPlanOutcome<DeploymentPlanResultApiModel>> ExecutePlanAsync(
            DeploymentPlanRequestApiModel? request,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Project))
            {
                return DeploymentPlanOutcome<DeploymentPlanResultApiModel>.BadRequest("Project name must be provided.");
            }

            var project = _projectsPersistentSource.GetProject(request.Project);
            if (project == null)
            {
                return DeploymentPlanOutcome<DeploymentPlanResultApiModel>.NotFound($"Project '{request.Project}' does not exist.");
            }

            if (request.TargetMode == DeploymentTargetMode.NewEphemeralEnvironment)
            {
                return await ExecuteEphemeralPlanAsync(project, request, user, cancellationToken);
            }

            return await ExecuteExistingEnvironmentPlanAsync(project, request, user, cancellationToken);
        }

        private async Task<DeploymentPlanOutcome<DeploymentPlanResultApiModel>> ExecuteExistingEnvironmentPlanAsync(
            ProjectApiModel project,
            DeploymentPlanRequestApiModel request,
            ClaimsPrincipal user,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(request.Environment))
            {
                return DeploymentPlanOutcome<DeploymentPlanResultApiModel>.BadRequest("Environment name must be provided.");
            }

            var reservedProperty = request.RequestProperties?
                .FirstOrDefault(p => TerraformDestroyOperationConstants.IsReservedLifecycleProperty(p?.PropertyName));
            if (reservedProperty != null)
            {
                return DeploymentPlanOutcome<DeploymentPlanResultApiModel>.BadRequest(
                    $"Request property '{reservedProperty.PropertyName}' is reserved for internal lifecycle operations.");
            }

            var environment = _environmentsPersistentSource.GetEnvironment(request.Environment);
            if (environment == null)
            {
                return DeploymentPlanOutcome<DeploymentPlanResultApiModel>.NotFound($"Environment '{request.Environment}' does not exist.");
            }

            if (environment.IsEphemeral && IsEphemeralBlockedForDeploy(environment.EphemeralState))
            {
                return DeploymentPlanOutcome<DeploymentPlanResultApiModel>.Conflict(
                    $"Cannot submit deployments to ephemeral environment '{environment.EnvironmentName}' while it is in '{environment.EphemeralState}' state.");
            }

            if (!_securityPrivilegesChecker.CanModifyEnvironment(user, request.Environment))
            {
                var username = _claimsPrincipalReader.GetUserFullDomainName(user);
                return DeploymentPlanOutcome<DeploymentPlanResultApiModel>.Forbidden(
                    $"Forbidden request to {request.Environment} from {username}");
            }

            if (!string.IsNullOrEmpty(request.BuildUrl)
                && request.BuildUrl.StartsWith(BuildDetails.CatalogSentinel, StringComparison.OrdinalIgnoreCase))
            {
                return DeploymentPlanOutcome<DeploymentPlanResultApiModel>.BadRequest(
                    "BuildUrl must not use the reserved catalog scheme.");
            }

            var projectComponents = (_projectsPersistentSource.GetComponentsForProject(project.ProjectName) ?? Array.Empty<ComponentApiModel>())
                .Where(c => c != null)
                .ToList();

            var selectedComponents = ResolveSelectedComponents(request, projectComponents, user, out var selectionError);
            if (selectionError != null)
            {
                return DeploymentPlanOutcome<DeploymentPlanResultApiModel>.BadRequest(selectionError);
            }

            var hasBuildMetadata = HasBuildMetadata(request);
            var assessment = DeploymentArtifactResolver.AssessPlan(selectedComponents, hasBuildMetadata);
            if (assessment.RejectionReason != null)
            {
                return DeploymentPlanOutcome<DeploymentPlanResultApiModel>.BadRequest(assessment.RejectionReason);
            }

            var properties = request.RequestProperties != null
                ? new List<RequestProperty>(request.RequestProperties)
                : new List<RequestProperty>();

            if (environment.IsEphemeral)
            {
                properties.Add(new RequestProperty
                {
                    PropertyName = TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName,
                    PropertyValue = environment.EnvironmentId.ToString(CultureInfo.InvariantCulture)
                });
            }

            var dto = new RequestDto
            {
                Project = project.ProjectName,
                Environment = environment.EnvironmentName,
                Components = selectedComponents.Select(c => c.ComponentName).ToList(),
                BuildUrl = hasBuildMetadata ? request.BuildUrl : BuildDetails.CatalogSentinel,
                BuildText = hasBuildMetadata ? request.BuildText : null,
                BuildNum = hasBuildMetadata ? request.BuildNum : null,
                VstsUrl = request.VstsUrl,
                Pinned = request.Pinned,
                RequestProperties = properties
            };

            var status = await _requestService.CreateRequestAsync(dto, user, cancellationToken);
            if (status == null || status.Id <= 0)
            {
                return DeploymentPlanOutcome<DeploymentPlanResultApiModel>.BadRequest(status?.Status ?? "Failed to create request.");
            }

            return DeploymentPlanOutcome<DeploymentPlanResultApiModel>.Ok(new DeploymentPlanResultApiModel
            {
                TargetMode = DeploymentTargetMode.ExistingEnvironment,
                RequestId = status.Id,
                RequestIds = new List<int> { status.Id },
                EnvironmentId = environment.EnvironmentId,
                EnvironmentName = environment.EnvironmentName,
                Status = status.Status ?? "Pending",
                EffectiveArtifactMode = assessment.EffectiveArtifactMode
            });
        }

        private async Task<DeploymentPlanOutcome<DeploymentPlanResultApiModel>> ExecuteEphemeralPlanAsync(
            ProjectApiModel project,
            DeploymentPlanRequestApiModel request,
            ClaimsPrincipal user,
            CancellationToken cancellationToken)
        {
            int? baseEnvironmentId = null;
            if (!string.IsNullOrWhiteSpace(request.BaseEnvironmentName))
            {
                var baseEnv = _environmentsPersistentSource.GetEnvironment(request.BaseEnvironmentName);
                if (baseEnv == null)
                {
                    return DeploymentPlanOutcome<DeploymentPlanResultApiModel>.BadRequest(
                        $"Base environment '{request.BaseEnvironmentName}' does not exist.");
                }

                baseEnvironmentId = baseEnv.EnvironmentId;
            }

            var provisionRequest = new EphemeralEnvironmentProvisionRequestApiModel
            {
                ProjectId = project.ProjectId,
                TemplateId = request.BlueprintId,
                EnvironmentName = request.EnvironmentName,
                EnvironmentTier = string.IsNullOrWhiteSpace(request.TierName) ? "ephemeral" : request.TierName,
                TtlMinutes = request.TtlHours.HasValue ? request.TtlHours.Value * 60 : null,
                BaseEnvironmentId = baseEnvironmentId,
                ParameterOverrides = request.Parameters != null
                    ? new Dictionary<string, string>(request.Parameters, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                BuildNum = request.BuildNum,
                BuildUrl = request.BuildUrl,
                BuildText = request.BuildText
            };

            var outcome = await _ephemeralProvisioner.ProvisionAsync(provisionRequest, user, cancellationToken);
            if (outcome.Kind != EphemeralOutcomeKind.Ok || outcome.Value == null)
            {
                var message = outcome.ErrorMessage ?? "Failed to provision ephemeral environment.";
                return outcome.Kind switch
                {
                    EphemeralOutcomeKind.Forbidden => DeploymentPlanOutcome<DeploymentPlanResultApiModel>.Forbidden(message),
                    EphemeralOutcomeKind.NotFound => DeploymentPlanOutcome<DeploymentPlanResultApiModel>.NotFound(message),
                    EphemeralOutcomeKind.Conflict => DeploymentPlanOutcome<DeploymentPlanResultApiModel>.Conflict(message),
                    _ => DeploymentPlanOutcome<DeploymentPlanResultApiModel>.BadRequest(message)
                };
            }

            var response = outcome.Value;
            var requestIds = response.ProvisionRequestIds ?? new List<int>();
            return DeploymentPlanOutcome<DeploymentPlanResultApiModel>.Ok(new DeploymentPlanResultApiModel
            {
                TargetMode = DeploymentTargetMode.NewEphemeralEnvironment,
                RequestId = requestIds.FirstOrDefault() is var firstId && firstId > 0 ? firstId : null,
                RequestIds = requestIds,
                EnvironmentId = response.Environment?.EnvironmentId,
                EnvironmentName = response.Environment?.EnvironmentName,
                Status = response.Environment?.EphemeralState ?? EphemeralEnvironmentStates.Provisioning,
                EffectiveArtifactMode = HasBuildMetadata(request)
                    ? DeploymentArtifactMode.Build
                    : DeploymentArtifactMode.None
            });
        }

        private List<ComponentApiModel> ResolveSelectedComponents(
            DeploymentPlanRequestApiModel request,
            List<ComponentApiModel> projectComponents,
            ClaimsPrincipal user,
            out string? error)
        {
            error = null;

            if (request.Components != null && request.Components.Count > 0)
            {
                var byName = projectComponents
                    .GroupBy(c => c.ComponentName, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                var resolved = new List<ComponentApiModel>();
                var missing = new List<string>();
                foreach (var name in request.Components)
                {
                    if (byName.TryGetValue(name, out var component))
                    {
                        resolved.Add(component);
                    }
                    else
                    {
                        missing.Add(name);
                    }
                }

                if (missing.Count > 0)
                {
                    error = $"The following components do not exist for project '{request.Project}': {string.Join(", ", missing.Select(m => $"'{m}'"))}.";
                    return new List<ComponentApiModel>();
                }

                return resolved;
            }

            if (request.TargetMode == DeploymentTargetMode.NewEphemeralEnvironment && request.BlueprintId.HasValue)
            {
                var bpOutcome = _blueprintStore.GetTemplate(request.BlueprintId.Value, user);
                if (bpOutcome.Kind == EphemeralOutcomeKind.Ok && bpOutcome.Value != null)
                {
                    var byId = projectComponents
                        .Where(c => c.ComponentId.HasValue)
                        .GroupBy(c => c.ComponentId!.Value)
                        .ToDictionary(g => g.Key, g => g.First());
                    return (bpOutcome.Value.ProvisionComponentIds ?? Array.Empty<int>())
                        .Where(id => byId.ContainsKey(id))
                        .Select(id => byId[id])
                        .ToList();
                }
            }

            error = "At least one component must be selected.";
            return new List<ComponentApiModel>();
        }

        private static bool HasBuildMetadata(DeploymentPlanRequestApiModel request)
            => !string.IsNullOrWhiteSpace(request.BuildUrl)
               || !string.IsNullOrWhiteSpace(request.BuildText)
               || !string.IsNullOrWhiteSpace(request.BuildNum);

        private static bool IsEphemeralBlockedForDeploy(string? state)
            => string.Equals(state, EphemeralEnvironmentStates.TearingDown, StringComparison.OrdinalIgnoreCase)
               || string.Equals(state, EphemeralEnvironmentStates.TornDown, StringComparison.OrdinalIgnoreCase)
               || string.Equals(state, EphemeralEnvironmentStates.TeardownFailed, StringComparison.OrdinalIgnoreCase);
    }
}
