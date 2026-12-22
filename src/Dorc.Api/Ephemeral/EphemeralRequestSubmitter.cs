using System.Globalization;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Dorc.Api.Interfaces;
using Dorc.Api.Model;
using Dorc.ApiModel;
using Dorc.Core;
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
        bool HasNonCatalogValidationComponents = false);

    public interface IEphemeralRequestSubmitter
    {
        Task<int> SubmitAsync(
            EphemeralComponentSubmission submission,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default);
    }

    public sealed class EphemeralRequestSubmitter : IEphemeralRequestSubmitter
    {
        private readonly IRequestService _requestService;
        private readonly IRequestsPersistentSource _requestsPersistentSource;
        private readonly IClaimsPrincipalReader _claimsPrincipalReader;
        private readonly DeploymentRequestDetailSerializer _detailSerializer;
        private readonly Func<DateTimeOffset> _timeProvider;

        public EphemeralRequestSubmitter(
            IRequestService requestService,
            IRequestsPersistentSource requestsPersistentSource,
            IClaimsPrincipalReader claimsPrincipalReader,
            DeploymentRequestDetailSerializer detailSerializer)
            : this(requestService, requestsPersistentSource, claimsPrincipalReader, detailSerializer, timeProvider: null)
        {
        }

        internal EphemeralRequestSubmitter(
            IRequestService requestService,
            IRequestsPersistentSource requestsPersistentSource,
            IClaimsPrincipalReader claimsPrincipalReader,
            DeploymentRequestDetailSerializer detailSerializer,
            Func<DateTimeOffset>? timeProvider)
        {
            _requestService = requestService;
            _requestsPersistentSource = requestsPersistentSource;
            _claimsPrincipalReader = claimsPrincipalReader;
            _detailSerializer = detailSerializer;
            _timeProvider = timeProvider ?? (() => DateTimeOffset.UtcNow);
        }

        public async Task<int> SubmitAsync(
            EphemeralComponentSubmission submission,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default)
        {
            var requestProperties = CopyRequestPropertiesWithEnvironmentId(
                submission.RequestProperties,
                submission.EnvironmentId);

            var allCatalog = submission.Components.All(EphemeralParameterResolver.IsCatalogTerraformComponent);
            var requestDto = BuildRequestDto(submission, requestProperties, allCatalog);
            var status = await CreateOrFallbackDestroyAsync(requestDto, submission, requestProperties, user, cancellationToken);

            if (status is null || status.Id <= 0)
            {
                throw new InvalidOperationException(status?.Status ?? "Failed to submit deployment request.");
            }

            if (submission.IsDestroy && !allCatalog)
            {
                BackfillNonCatalogDestroyMetadata(status.Id, submission);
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
            if (resolvedBuildUrl.StartsWith(BuildDetails.CatalogSentinel, StringComparison.OrdinalIgnoreCase))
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

        private static RequestDto BuildRequestDto(
            EphemeralComponentSubmission submission,
            List<RequestProperty> requestProperties,
            bool allCatalog)
        {
            var effectiveAllCatalog = allCatalog && !submission.HasNonCatalogValidationComponents;
            var resolvedBuildUrl = !string.IsNullOrWhiteSpace(submission.BuildUrl)
                ? submission.BuildUrl.Trim().ReplaceLineEndings(string.Empty)
                : ((effectiveAllCatalog || submission.IsDestroy) ? BuildDetails.CatalogSentinel : string.Empty);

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
                resolvedBuildUrl.StartsWith(BuildDetails.CatalogSentinel, StringComparison.OrdinalIgnoreCase))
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
            try
            {
                return await _requestService.CreateRequestAsync(requestDto, user, cancellationToken);
            }
            catch (InvalidOperationException ex)
                when (submission.IsDestroy && ex.Message.Contains("Cannot find deployment component", StringComparison.OrdinalIgnoreCase))
            {
                return SubmitPinnedDestroyFallback(requestDto, submission, requestProperties, user);
            }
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

        private void BackfillNonCatalogDestroyMetadata(int requestId, EphemeralComponentSubmission submission)
        {
            var nonCatalogComponentId = submission.Components
                .First(c => !EphemeralParameterResolver.IsCatalogTerraformComponent(c))
                .ComponentId;
            var priorRequest = _requestsPersistentSource.GetLatestAppliedRequestForEnvironment(
                submission.EnvironmentName,
                submission.Project.ProjectName,
                nonCatalogComponentId);
            if (priorRequest is not null)
            {
                _requestsPersistentSource.BackfillRequestBuildMetadata(
                    requestId,
                    priorRequest.BuildUri,
                    priorRequest.DropLocation,
                    priorRequest.BuildNumber);
            }
        }

        private static string? TryExtractVstsBuildUri(string? rawBuildUrl)
        {
            if (string.IsNullOrWhiteSpace(rawBuildUrl))
            {
                return null;
            }

            var match = Regex.Match(
                rawBuildUrl,
                @"(?:[?&]buildId=|/_apis/build/Builds/)(\d+)",
                RegexOptions.IgnoreCase);
            return match.Success
                ? $"vstfs:///Build/Build/{match.Groups[1].Value}"
                : null;
        }
    }
}
