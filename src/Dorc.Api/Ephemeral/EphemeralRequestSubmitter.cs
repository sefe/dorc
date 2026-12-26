using System.Globalization;
using System.Security.Claims;
using Dorc.Api.Interfaces;
using Dorc.Api.Model;
using Dorc.ApiModel;
using Dorc.Core;
using Dorc.Core.Interfaces;
using Dorc.PersistentData;
using Dorc.PersistentData.Model;
using Dorc.PersistentData.Sources.Interfaces;

namespace Dorc.Api.Ephemeral
{
    public sealed record EphemeralComponentSubmission(
        ProjectApiModel Project,
        string EnvironmentName,
        IReadOnlyList<ComponentApiModel> Components,
        List<RequestProperty> RequestProperties,
        int EnvironmentId,
        string? BuildNum = null,
        string? BuildUrl = null,
        string? BuildText = null,
        bool IsDestroy = false,
        bool HasNonCatalogLifecycleComponents = false);

    public interface IEphemeralRequestSubmitter
    {
        Task<int> SubmitAsync(
            EphemeralComponentSubmission submission,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default);

        void CancelRequest(
            int requestId,
            DeploymentRequestStatus nextStatus,
            ClaimsPrincipal user);

        IReadOnlyList<RequestProperty> GetProvisionedRequestProperties(
            int environmentId,
            string projectName);
    }

    public sealed class EphemeralRequestSubmitter : IEphemeralRequestSubmitter
    {
        private readonly IRequestService _requestService;
        private readonly IRequestsPersistentSource _requestsPersistentSource;
        private readonly IProjectsPersistentSource _projectsPersistentSource;
        private readonly IClaimsPrincipalReader _claimsPrincipalReader;
        private readonly IDeploymentRequestDetailSerializer _detailSerializer;
        private readonly IPropertiesPersistentSource? _propertiesPersistentSource;
        private readonly Func<DateTimeOffset> _timeProvider;

        public EphemeralRequestSubmitter(
            IRequestService requestService,
            IRequestsPersistentSource requestsPersistentSource,
            IProjectsPersistentSource projectsPersistentSource,
            IClaimsPrincipalReader claimsPrincipalReader,
            IDeploymentRequestDetailSerializer detailSerializer,
            IPropertiesPersistentSource? propertiesPersistentSource = null)
            : this(
                requestService,
                requestsPersistentSource,
                projectsPersistentSource,
                claimsPrincipalReader,
                detailSerializer,
                timeProvider: null,
                propertiesPersistentSource)
        {
        }

        internal EphemeralRequestSubmitter(
            IRequestService requestService,
            IRequestsPersistentSource requestsPersistentSource,
            IProjectsPersistentSource projectsPersistentSource,
            IClaimsPrincipalReader claimsPrincipalReader,
            IDeploymentRequestDetailSerializer detailSerializer,
            Func<DateTimeOffset>? timeProvider,
            IPropertiesPersistentSource? propertiesPersistentSource = null)
        {
            _requestService = requestService;
            _requestsPersistentSource = requestsPersistentSource;
            _projectsPersistentSource = projectsPersistentSource;
            _claimsPrincipalReader = claimsPrincipalReader;
            _detailSerializer = detailSerializer;
            _propertiesPersistentSource = propertiesPersistentSource;
            _timeProvider = timeProvider ?? (() => DateTimeOffset.UtcNow);
        }

        public void CancelRequest(
            int requestId,
            DeploymentRequestStatus nextStatus,
            ClaimsPrincipal user)
        {
            var username = _claimsPrincipalReader.GetUserFullDomainName(user);
            _requestsPersistentSource.UpdateRequestStatus(
                requestId,
                nextStatus,
                username,
                _timeProvider());
        }

        public IReadOnlyList<RequestProperty> GetProvisionedRequestProperties(
            int environmentId,
            string projectName) =>
            _requestsPersistentSource.GetProvisionedRequestPropertiesForEnvironment(environmentId, projectName);

        public async Task<int> SubmitAsync(
            EphemeralComponentSubmission submission,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var requestProperties = CopyRequestPropertiesWithEnvironmentId(
                submission.RequestProperties,
                submission.EnvironmentId);

            var allCatalog = submission.Components.All(EphemeralParameterResolver.IsCatalogTerraformComponent);
            DeploymentRequestApiModel? priorNonCatalogRequest = null;
            if (submission.IsDestroy && !allCatalog)
            {
                priorNonCatalogRequest = ResolvePriorNonCatalogRequest(submission);
                if (submission.Components.Any(c => c.ComponentType == ComponentType.PowerShell))
                {
                    AppendMissingUnscopedPowerShellOverrides(requestProperties, priorNonCatalogRequest);
                }
            }

            var requestDto = BuildRequestDto(submission, requestProperties, allCatalog);
            var status = await CreateOrFallbackDestroyAsync(requestDto, submission, requestProperties, user, cancellationToken);

            if (status is null || status.Id <= 0)
            {
                throw new InvalidOperationException(status?.Status ?? "Failed to submit deployment request.");
            }

            if (priorNonCatalogRequest is not null)
            {
                _requestsPersistentSource.BackfillRequestBuildMetadata(
                    status.Id,
                    priorNonCatalogRequest.BuildUri,
                    priorNonCatalogRequest.DropLocation,
                    priorNonCatalogRequest.BuildNumber);
            }

            return status.Id;
        }

        private static List<RequestProperty> CopyRequestPropertiesWithEnvironmentId(
            IReadOnlyList<RequestProperty> source,
            int environmentId)
        {
            var copy = new List<RequestProperty>(source.Count + 1);
            copy.AddRange(source);
            var hasEnvironmentIdProperty = copy.Any(p => string.Equals(
                p.PropertyName,
                TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName,
                StringComparison.OrdinalIgnoreCase));
            if (!hasEnvironmentIdProperty)
            {
                copy.Add(new RequestProperty
                {
                    PropertyName = TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName,
                    PropertyValue = environmentId.ToString(CultureInfo.InvariantCulture)
                });
            }

            return copy;
        }

        public static string ResolveDefaultBuildText(
            ProjectApiModel project,
            string resolvedBuildUrl,
            string resolvedBuildNum)
        {
            if (resolvedBuildUrl.StartsWith(CatalogSentinels.CatalogSchemePrefix, StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }

            if (project.SourceControlType == SourceControlType.GitHub &&
                !string.IsNullOrWhiteSpace(project.ArtefactsSubPaths))
            {
                var firstWorkflow = project.ArtefactsSubPaths
                    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(firstWorkflow))
                {
                    return firstWorkflow;
                }
            }

            return resolvedBuildNum;
        }

        private static bool IsArtifactlessComponent(ComponentApiModel component) =>
            EphemeralParameterResolver.IsCatalogTerraformComponent(component) ||
            component.ComponentType == ComponentType.PowerShell;

        private static RequestDto BuildRequestDto(
            EphemeralComponentSubmission submission,
            List<RequestProperty> requestProperties,
            bool allCatalog)
        {
            var allArtifactless = allCatalog || submission.Components.All(IsArtifactlessComponent);
            var effectiveArtifactless = allArtifactless && !submission.HasNonCatalogLifecycleComponents;
            var hasExplicitBuild = !string.IsNullOrWhiteSpace(submission.BuildUrl) ||
                                   !string.IsNullOrWhiteSpace(submission.BuildNum);
            var resolvedBuildUrl = !string.IsNullOrWhiteSpace(submission.BuildUrl)
                ? submission.BuildUrl.Trim().ReplaceLineEndings(string.Empty)
                : ((!hasExplicitBuild && (effectiveArtifactless || submission.IsDestroy))
                    ? CatalogSentinels.CatalogSchemePrefix
                    : string.Empty);

            var extractedVstsBuildUri = TryExtractVstsBuildUri(resolvedBuildUrl);
            var resolvedVstsUrl = ResolveVstsUrl(submission, resolvedBuildUrl, extractedVstsBuildUri);
            if (!string.IsNullOrWhiteSpace(resolvedVstsUrl) &&
                resolvedVstsUrl.StartsWith("vstfs", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(submission.Project.ArtefactsUrl))
            {
                resolvedBuildUrl = submission.Project.ArtefactsUrl.Split(';')[0].Trim();
            }

            var resolvedBuildNum = !string.IsNullOrWhiteSpace(submission.BuildNum)
                ? submission.BuildNum.Trim().ReplaceLineEndings(string.Empty)
                : string.Empty;
            var resolvedBuildText = !string.IsNullOrWhiteSpace(submission.BuildText)
                ? submission.BuildText.Trim().ReplaceLineEndings(string.Empty)
                : ResolveDefaultBuildText(submission.Project, resolvedBuildUrl, resolvedBuildNum);

            return new RequestDto
            {
                Project = submission.Project.ProjectName,
                Environment = submission.EnvironmentName,
                BuildUrl = resolvedBuildUrl,
                VstsUrl = resolvedVstsUrl,
                BuildText = resolvedBuildText,
                BuildNum = resolvedBuildNum,
                Components = submission.Components.Select(c => c.ComponentName).ToList(),
                RequestProperties = requestProperties
            };
        }

        private static string? ResolveVstsUrl(
            EphemeralComponentSubmission submission,
            string resolvedBuildUrl,
            string? extractedVstsBuildUri)
        {
            if (string.IsNullOrWhiteSpace(submission.BuildUrl) ||
                resolvedBuildUrl.StartsWith(CatalogSentinels.CatalogSchemePrefix, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var isVstsOrGitHub =
                submission.Project.SourceControlType == SourceControlType.GitHub ||
                resolvedBuildUrl.StartsWith("vstfs", StringComparison.OrdinalIgnoreCase) ||
                extractedVstsBuildUri is not null;
            return isVstsOrGitHub ? (extractedVstsBuildUri ?? resolvedBuildUrl) : null;
        }

        private async Task<RequestStatusDto?> CreateOrFallbackDestroyAsync(
            RequestDto requestDto,
            EphemeralComponentSubmission submission,
            List<RequestProperty> requestProperties,
            ClaimsPrincipal user,
            CancellationToken cancellationToken)
        {
            if (submission.IsDestroy && HasComponentsOutsideProjectGraph(submission))
            {
                cancellationToken.ThrowIfCancellationRequested();
                return SubmitPinnedDestroyFallback(requestDto, submission, requestProperties, user);
            }

            return await _requestService.CreateRequestAsync(requestDto, user, cancellationToken);
        }

        private bool HasComponentsOutsideProjectGraph(EphemeralComponentSubmission submission)
        {
            var components = submission.Project.ProjectId > 0
                ? _projectsPersistentSource.GetComponentsForProject(submission.Project.ProjectId)
                : _projectsPersistentSource.GetComponentsForProject(submission.Project.ProjectName);
            var flattened = components is null
                ? new List<ComponentApiModel>()
                : EphemeralParameterResolver.FlattenComponents(components).ToList();

            var currentIds = flattened
                .Where(c => c.ComponentId.HasValue)
                .Select(c => c.ComponentId!.Value)
                .ToHashSet();
            var currentNames = flattened
                .Where(c => !string.IsNullOrWhiteSpace(c.ComponentName))
                .Select(c => c.ComponentName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            return submission.Components.Any(c =>
                (c.ComponentId.HasValue && !currentIds.Contains(c.ComponentId.Value)) ||
                (!string.IsNullOrWhiteSpace(c.ComponentName) && !currentNames.Contains(c.ComponentName)));
        }

        private RequestStatusDto SubmitPinnedDestroyFallback(
            RequestDto requestDto,
            EphemeralComponentSubmission submission,
            List<RequestProperty> requestProperties,
            ClaimsPrincipal user)
        {
            var detail = new DeploymentRequestDetail
            {
                EnvironmentName = submission.EnvironmentName,
                BuildDetail = new BuildDetail
                {
                    Project = submission.Project.ProjectName,
                    BuildNumber = requestDto.BuildNum ?? string.Empty,
                    DropLocation = string.Empty,
                    Uri = requestDto.VstsUrl ?? string.Empty
                },
                Components = requestDto.Components.ToList(),
                Properties = requestProperties
                    .Select(p => new PropertyPair(p.PropertyName, p.PropertyValue) { IsSensitive = p.IsSensitive })
                    .ToList()
            };

            var submittedId = _requestsPersistentSource.SubmitRequest(new DeploymentRequest
            {
                RequestDetails = _detailSerializer.Serialize(detail),
                UserName = _claimsPrincipalReader.GetUserFullDomainName(user),
                RequestedTime = _timeProvider().UtcDateTime,
                Project = submission.Project.ProjectName,
                Environment = submission.EnvironmentName,
                BuildNumber = requestDto.BuildNum ?? string.Empty,
                Components = string.Join("|", requestDto.Components)
            });

            return new RequestStatusDto
            {
                Id = submittedId,
                Status = DeploymentRequestStatus.Pending.ToString()
            };
        }

        private DeploymentRequestApiModel? ResolvePriorNonCatalogRequest(EphemeralComponentSubmission submission)
        {
            var nonCatalogComponentId = submission.Components
                .First(c => !EphemeralParameterResolver.IsCatalogTerraformComponent(c))
                .ComponentId;
            var priorRequest = _requestsPersistentSource.GetLatestAppliedRequestForEnvironment(
                submission.EnvironmentName,
                submission.Project.ProjectName,
                nonCatalogComponentId);
            if (priorRequest is null &&
                submission.Components.Any(c => c.ComponentType == ComponentType.PowerShell))
            {
                priorRequest = _requestsPersistentSource.FindLatestNonDestroyPowerShellProvisionRequest(
                    submission.EnvironmentName,
                    submission.Project.ProjectName,
                    submission.EnvironmentId > 0 ? submission.EnvironmentId : null);
            }

            return priorRequest;
        }

        private void AppendMissingUnscopedPowerShellOverrides(
            List<RequestProperty> destroyProperties,
            DeploymentRequestApiModel? priorRequest)
        {
            if (string.IsNullOrWhiteSpace(priorRequest?.RequestDetails))
            {
                return;
            }

            DeploymentRequestDetail? priorRequestDetail;
            try
            {
                priorRequestDetail = _detailSerializer.Deserialize(priorRequest.RequestDetails);
            }
            catch (Exception)
            {
                return;
            }

            if (priorRequestDetail?.Properties is null || priorRequestDetail.Properties.Count == 0)
            {
                return;
            }

            var existingNames = new HashSet<string>(
                destroyProperties.Select(p => p.PropertyName),
                StringComparer.OrdinalIgnoreCase);

            foreach (var prop in priorRequestDetail.Properties)
            {
                if (string.IsNullOrWhiteSpace(prop.Name) ||
                    prop.IsSensitive ||
                    prop.Name.Contains(':', StringComparison.Ordinal) ||
                    TerraformDestroyOperationConstants.IsReservedLifecycleProperty(prop.Name) ||
                    (_propertiesPersistentSource?.IsPropertySecure(prop.Name) == true) ||
                    !existingNames.Add(prop.Name))
                {
                    continue;
                }

                destroyProperties.Add(new RequestProperty
                {
                    PropertyName = prop.Name,
                    PropertyValue = prop.Value
                });
            }
        }

        private static string? TryExtractVstsBuildUri(string? rawBuildUrl)
        {
            if (string.IsNullOrWhiteSpace(rawBuildUrl))
            {
                return null;
            }

            return CatalogSentinels.TryParseBuildIdFromUri(rawBuildUrl, out var buildId)
                ? FormattableString.Invariant($"vstfs:///Build/Build/{buildId}")
                : null;
        }
    }
}
