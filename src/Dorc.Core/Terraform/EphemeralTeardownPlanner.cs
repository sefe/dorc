using System.Globalization;
using System.Xml.Linq;
using Dorc.ApiModel;
using Dorc.PersistentData.Sources;
using Dorc.PersistentData.Sources.Interfaces;

namespace Dorc.Core.Terraform
{
    public sealed class EphemeralTeardownPlanner : IEphemeralTeardownPlanner
    {
        private readonly IProjectsPersistentSource _projectsPersistentSource;
        private readonly IEnvironmentsPersistentSource _environmentsPersistentSource;
        private readonly IRequestsPersistentSource _requestsPersistentSource;

        public EphemeralTeardownPlanner(
            IProjectsPersistentSource projectsPersistentSource,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IRequestsPersistentSource requestsPersistentSource)
        {
            _projectsPersistentSource = projectsPersistentSource;
            _environmentsPersistentSource = environmentsPersistentSource;
            _requestsPersistentSource = requestsPersistentSource;
        }

        public EphemeralTeardownPlan ResolveTeardownPlan(
            EnvironmentApiModel environment,
            EnvironmentTemplateApiModel? template,
            bool includeInventoryAndStatusFallback = false)
        {
            ArgumentNullException.ThrowIfNull(environment);

            var allComponents = CollectCandidateComponents(environment, template);
            var leafTerraformComponents = allComponents
                .Where(entry => IsLeafTerraformComponent(entry.Component))
                .ToList();
            var byId = allComponents
                .Where(entry => entry.Component.ComponentType == ComponentType.Terraform && entry.Component.ComponentId.HasValue)
                .ToLookup(entry => entry.Component.ComponentId!.Value);

            var durableOrderedIds = _requestsPersistentSource.GetProvisionedComponentIdsForEnvironment(environment.EnvironmentId)
                ?? Array.Empty<int>();
            if (durableOrderedIds.Any(id => !byId.Contains(id)))
            {
                return new EphemeralTeardownPlan(Array.Empty<EphemeralTeardownBatch>(), true);
            }

            var isUnprovisioned = IsUnprovisioned(environment, durableOrderedIds);
            var orderedCandidateIds = BuildOrderedCandidateIds(
                environment, template, durableOrderedIds, byId, leafTerraformComponents, isUnprovisioned, includeInventoryAndStatusFallback);

            if (!TrySelectComponents(
                    environment.EnvironmentId, template, durableOrderedIds, orderedCandidateIds, byId,
                    leafTerraformComponents, isUnprovisioned, out var selected))
            {
                return new EphemeralTeardownPlan(Array.Empty<EphemeralTeardownBatch>(), true);
            }

            var batches = BuildReverseOrderBatches(environment.EnvironmentName, selected);
            return new EphemeralTeardownPlan(batches, false);
        }

        public IReadOnlyList<DeploymentRequestApiModel> GetNonTerminalNonProdRequests()
        {
            var primary = _requestsPersistentSource.GetRequestsWithStatus(
                DeploymentRequestStatus.Pending,
                DeploymentRequestStatus.Running,
                DeploymentRequestStatus.Requesting,
                DeploymentRequestStatus.WaitingConfirmation,
                isProd: false);
            var secondary = _requestsPersistentSource.GetRequestsWithStatus(
                DeploymentRequestStatus.Confirmed,
                DeploymentRequestStatus.Paused,
                DeploymentRequestStatus.Restarting,
                isProd: false);
            var cancelling = _requestsPersistentSource.GetRequestsWithStatus(
                DeploymentRequestStatus.Cancelling,
                isProd: false);
            return primary.Concat(secondary).Concat(cancelling).ToList();
        }

        public IReadOnlyList<DeploymentRequestApiModel> GetNonTerminalRequestsForEnvironment(
            string environmentName,
            IReadOnlyList<DeploymentRequestApiModel>? nonTerminalRequests = null)
        {
            var source = nonTerminalRequests ?? GetNonTerminalNonProdRequests();
            return source
                .Where(request => string.Equals(request.EnvironmentName, environmentName, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        public bool HasActiveDestroyRequest(string environmentName) =>
            HasActiveDestroyRequest(environmentName, GetNonTerminalNonProdRequests());

        public bool HasActiveDestroyRequest(
            string environmentName,
            IReadOnlyList<DeploymentRequestApiModel> nonTerminalRequests)
        {
            ArgumentNullException.ThrowIfNull(nonTerminalRequests);
            return nonTerminalRequests.Any(request =>
                string.Equals(request.EnvironmentName, environmentName, StringComparison.OrdinalIgnoreCase)
                && RequestsPersistentSource.IsDestroyRequestXml(request.RequestDetails));
        }

        public IReadOnlyList<InFlightNonDestroyRequestDecision> SelectInFlightNonDestroyRequests(string environmentName) =>
            SelectInFlightNonDestroyRequests(environmentName, GetNonTerminalNonProdRequests());

        public IReadOnlyList<InFlightNonDestroyRequestDecision> SelectInFlightNonDestroyRequests(
            string environmentName,
            IReadOnlyList<DeploymentRequestApiModel> nonTerminalRequests)
        {
            ArgumentNullException.ThrowIfNull(nonTerminalRequests);
            var decisions = new List<InFlightNonDestroyRequestDecision>();
            foreach (var request in nonTerminalRequests)
            {
                if (!string.Equals(request.EnvironmentName, environmentName, StringComparison.OrdinalIgnoreCase)
                    || RequestsPersistentSource.IsDestroyRequestXml(request.RequestDetails))
                {
                    continue;
                }

                decisions.Add(ClassifyInFlightRequest(request));
            }

            return decisions;
        }

        public bool HasInFlightCancellingNonDestroyRequests(string environmentName) =>
            HasInFlightCancellingNonDestroyRequests(environmentName, GetNonTerminalNonProdRequests());

        public bool HasInFlightCancellingNonDestroyRequests(
            string environmentName,
            IReadOnlyList<DeploymentRequestApiModel> nonTerminalRequests)
        {
            ArgumentNullException.ThrowIfNull(nonTerminalRequests);
            return nonTerminalRequests.Any(request =>
                string.Equals(request.EnvironmentName, environmentName, StringComparison.OrdinalIgnoreCase)
                && !RequestsPersistentSource.IsDestroyRequestXml(request.RequestDetails)
                && string.Equals(request.Status, DeploymentRequestStatus.Cancelling.ToString(), StringComparison.OrdinalIgnoreCase));
        }

        public static List<RequestProperty> BuildDestroyBatchProperties(
            int environmentId,
            EphemeralTeardownBatch batch,
            IReadOnlyList<RequestProperty>? provisionedRequestProperties,
            int totalBatchCount,
            bool deleteEnvironmentOnSuccess,
            string? batchCorrelationId,
            IReadOnlyList<int>? priorSiblingDestroyRequestIds = null)
        {
            ArgumentNullException.ThrowIfNull(batch);

            var destroyProperties = provisionedRequestProperties is not null
                ? new List<RequestProperty>(provisionedRequestProperties)
                : new List<RequestProperty>();

            destroyProperties.Add(new RequestProperty
            {
                PropertyName = TerraformDestroyOperationConstants.PropertyName,
                PropertyValue = TerraformDestroyOperationConstants.DestroyValue
            });
            destroyProperties.Add(new RequestProperty
            {
                PropertyName = TerraformDestroyOperationConstants.IsDestroyPropertyName,
                PropertyValue = "true"
            });
            destroyProperties.Add(new RequestProperty
            {
                PropertyName = TerraformDestroyOperationConstants.DestroyOrderPreReversedPropertyName,
                PropertyValue = "true"
            });
            destroyProperties.Add(new RequestProperty
            {
                PropertyName = TerraformDestroyOperationConstants.DestroyComponentIdsPropertyName,
                PropertyValue = string.Join(",", batch.Components.Select(c => c.ComponentId))
            });
            destroyProperties.Add(new RequestProperty
            {
                PropertyName = TerraformDestroyOperationConstants.DeleteEnvironmentOnSuccessPropertyName,
                PropertyValue = deleteEnvironmentOnSuccess ? "true" : "false"
            });
            destroyProperties.Add(new RequestProperty
            {
                PropertyName = TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName,
                PropertyValue = environmentId.ToString(CultureInfo.InvariantCulture)
            });

            if (totalBatchCount > 1)
            {
                destroyProperties.Add(new RequestProperty
                {
                    PropertyName = TerraformDestroyOperationConstants.DestroyBatchCountPropertyName,
                    PropertyValue = totalBatchCount.ToString(CultureInfo.InvariantCulture)
                });
                if (!string.IsNullOrWhiteSpace(batchCorrelationId))
                {
                    destroyProperties.Add(new RequestProperty
                    {
                        PropertyName = TerraformDestroyOperationConstants.DestroyBatchCorrelationPropertyName,
                        PropertyValue = batchCorrelationId
                    });
                }
                if (priorSiblingDestroyRequestIds is { Count: > 0 })
                {
                    destroyProperties.Add(new RequestProperty
                    {
                        PropertyName = TerraformDestroyOperationConstants.SiblingDestroyRequestIdsPropertyName,
                        PropertyValue = string.Join(",", priorSiblingDestroyRequestIds)
                    });
                }
            }

            return destroyProperties;
        }

        public static void BackfillSiblingDestroyRequestIds(
            IRequestsPersistentSource requestsPersistentSource,
            IReadOnlyList<int> submittedRequestIds,
            string? batchCorrelationId = null)
        {
            ArgumentNullException.ThrowIfNull(requestsPersistentSource);
            ArgumentNullException.ThrowIfNull(submittedRequestIds);

            if (submittedRequestIds.Count <= 1)
            {
                return;
            }

            foreach (var requestId in submittedRequestIds)
            {
                var request = requestsPersistentSource.GetRequest(requestId);
                if (string.IsNullOrWhiteSpace(request?.RequestDetails))
                {
                    continue;
                }

                var siblingIds = submittedRequestIds.Where(id => id != requestId).ToList();
                var updatedXml = UpsertDestroyBatchPropertiesInXml(
                    request.RequestDetails,
                    siblingIds,
                    batchCorrelationId);
                requestsPersistentSource.UpdateRequestDetails(requestId, updatedXml);
            }
        }

        internal static string UpsertDestroyBatchPropertiesInXml(
            string requestDetailsXml,
            IReadOnlyList<int> siblingIds,
            string? batchCorrelationId)
        {
            var document = XDocument.Parse(requestDetailsXml, LoadOptions.PreserveWhitespace);
            var root = document.Root ?? throw new InvalidOperationException("RequestDetails XML has no root element.");
            var propertiesElement = root.Element("Properties");
            if (propertiesElement is null)
            {
                propertiesElement = new XElement("Properties");
                root.Add(propertiesElement);
            }

            UpsertPropertyPair(
                propertiesElement,
                TerraformDestroyOperationConstants.SiblingDestroyRequestIdsPropertyName,
                string.Join(",", siblingIds));

            if (!string.IsNullOrWhiteSpace(batchCorrelationId))
            {
                UpsertPropertyPair(
                    propertiesElement,
                    TerraformDestroyOperationConstants.DestroyBatchCorrelationPropertyName,
                    batchCorrelationId);
            }

            return document.ToString(SaveOptions.DisableFormatting);
        }

        private static void UpsertPropertyPair(XElement propertiesElement, string name, string value)
        {
            var existing = propertiesElement.Elements("PropertyPair")
                .FirstOrDefault(p => string.Equals(
                    (string?)p.Element("Name"),
                    name,
                    StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                var valueElement = existing.Element("Value");
                if (valueElement is not null)
                {
                    valueElement.Value = value;
                }
                else
                {
                    existing.Add(new XElement("Value", value));
                }
                return;
            }

            propertiesElement.Add(new XElement(
                "PropertyPair",
                new XElement("Name", name),
                new XElement("Value", value)));
        }

        private static InFlightNonDestroyRequestDecision ClassifyInFlightRequest(DeploymentRequestApiModel request)
        {
            if (string.Equals(request.Status, DeploymentRequestStatus.Cancelling.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                return new InFlightNonDestroyRequestDecision(request, null, true);
            }

            var isRunning =
                string.Equals(request.Status, DeploymentRequestStatus.Running.ToString(), StringComparison.OrdinalIgnoreCase)
                || string.Equals(request.Status, DeploymentRequestStatus.Requesting.ToString(), StringComparison.OrdinalIgnoreCase)
                || string.Equals(request.Status, DeploymentRequestStatus.Restarting.ToString(), StringComparison.OrdinalIgnoreCase);

            var nextStatus = isRunning
                ? DeploymentRequestStatus.Cancelling
                : DeploymentRequestStatus.Cancelled;

            return new InFlightNonDestroyRequestDecision(request, nextStatus, isRunning);
        }

        private List<(ProjectApiModel Project, ComponentApiModel Component)> CollectCandidateComponents(
            EnvironmentApiModel environment,
            EnvironmentTemplateApiModel? template)
        {
            var candidateProjects = ResolveCandidateProjects(environment.EnvironmentName, template);
            var allComponents = new List<(ProjectApiModel Project, ComponentApiModel Component)>();
            var seenProjectComponents = new HashSet<(int ProjectId, int ComponentId)>();

            foreach (var project in candidateProjects)
            {
                var projectComponents = _projectsPersistentSource.GetComponentsForProject(project.ProjectId);
                foreach (var component in FlattenComponents(projectComponents))
                {
                    AddComponentEntry(allComponents, seenProjectComponents, project, component);
                }
            }

            foreach (var (pinnedProject, pinnedComponent) in _requestsPersistentSource.GetProvisionedComponentDefinitionsForEnvironment(environment.EnvironmentId))
            {
                if (seenProjectComponents.Add((pinnedProject.ProjectId, pinnedComponent.ComponentId.GetValueOrDefault())))
                {
                    allComponents.Add((pinnedProject, pinnedComponent));
                }
            }

            return allComponents;
        }

        private List<ProjectApiModel> ResolveCandidateProjects(
            string environmentName,
            EnvironmentTemplateApiModel? template)
        {
            var candidateProjects = new List<ProjectApiModel>();
            var seenProjectIds = new HashSet<int>();

            if (template is not null)
            {
                var templateProject = _projectsPersistentSource.GetProject(template.ProjectId);
                if (templateProject is not null)
                {
                    seenProjectIds.Add(templateProject.ProjectId);
                    candidateProjects.Add(templateProject);
                }
            }

            var mappedProjects = _environmentsPersistentSource.GetMappedProjects(environmentName);
            if (mappedProjects is not null)
            {
                foreach (var mapped in mappedProjects)
                {
                    if (seenProjectIds.Add(mapped.ProjectId))
                    {
                        candidateProjects.Add(mapped);
                    }
                }
            }

            return candidateProjects;
        }

        private static void AddComponentEntry(
            List<(ProjectApiModel Project, ComponentApiModel Component)> allComponents,
            HashSet<(int ProjectId, int ComponentId)> seenProjectComponents,
            ProjectApiModel project,
            ComponentApiModel component)
        {
            if (!component.ComponentId.HasValue || component.ComponentType != ComponentType.Terraform)
            {
                allComponents.Add((project, component));
                return;
            }

            if (seenProjectComponents.Add((project.ProjectId, component.ComponentId.Value)))
            {
                allComponents.Add((project, component));
            }
        }

        private bool IsUnprovisioned(EnvironmentApiModel environment, IReadOnlyList<int> durableOrderedIds)
        {
            if (!string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.Provisioning, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.ProvisionFailed, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (durableOrderedIds.Count > 0)
            {
                return false;
            }

            var inventory = _requestsPersistentSource.GetTerraformInventoryForEnvironment(environment.EnvironmentId);
            return inventory is null || inventory.Count == 0;
        }

        private IEnumerable<int> BuildOrderedCandidateIds(
            EnvironmentApiModel environment,
            EnvironmentTemplateApiModel? template,
            IReadOnlyList<int> durableOrderedIds,
            ILookup<int, (ProjectApiModel Project, ComponentApiModel Component)> byId,
            List<(ProjectApiModel Project, ComponentApiModel Component)> leafTerraformComponents,
            bool isUnprovisioned,
            bool includeInventoryAndStatusFallback)
        {
            var baseIds = durableOrderedIds.Count > 0 || template is null || isUnprovisioned
                ? durableOrderedIds
                : template.ProvisionComponentIds.Where(byId.Contains);

            if (!includeInventoryAndStatusFallback)
            {
                return baseIds;
            }

            var fallbackIds = ResolveInventoryAndStatusFallbackIds(environment.EnvironmentId, leafTerraformComponents);
            return baseIds.Concat(fallbackIds);
        }

        private IEnumerable<int> ResolveInventoryAndStatusFallbackIds(
            int environmentId,
            List<(ProjectApiModel Project, ComponentApiModel Component)> leafTerraformComponents)
        {
            var inventoryIds = (_requestsPersistentSource.GetTerraformInventoryForEnvironment(environmentId)
                    ?? Array.Empty<TerraformInventoryProvenanceApiModel>())
                .Select(i => i.ComponentId)
                .ToHashSet();
            var recordedStatusNames = (_environmentsPersistentSource.GetEnvironmentComponentStatuses(environmentId)
                    ?? Array.Empty<EnvironmentComponentStatusModel>())
                .Where(s => !string.IsNullOrWhiteSpace(s.Component)
                    && !string.Equals(s.Status, "Cancelled", StringComparison.OrdinalIgnoreCase))
                .Select(s => s.Component!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            return leafTerraformComponents
                .Where(e => e.Component.ComponentId.HasValue)
                .Select(e => e.Component)
                .DistinctBy(c => c.ComponentId!.Value)
                .Where(c => inventoryIds.Contains(c.ComponentId!.Value) || recordedStatusNames.Contains(c.ComponentName))
                .Select(c => c.ComponentId!.Value);
        }

        private bool TrySelectComponents(
            int environmentId,
            EnvironmentTemplateApiModel? template,
            IReadOnlyList<int> durableOrderedIds,
            IEnumerable<int> orderedCandidateIds,
            ILookup<int, (ProjectApiModel Project, ComponentApiModel Component)> byId,
            List<(ProjectApiModel Project, ComponentApiModel Component)> leafTerraformComponents,
            bool isUnprovisioned,
            out List<(ProjectApiModel Project, ComponentApiModel Component)> selected)
        {
            selected = new List<(ProjectApiModel Project, ComponentApiModel Component)>();
            var selectedPairs = new HashSet<(int ProjectId, int ComponentId)>();

            foreach (var id in orderedCandidateIds)
            {
                if (!TryResolveEntriesForComponent(environmentId, id, template, byId[id].ToList(), out var resolvedEntries))
                {
                    return false;
                }

                AppendSelectedEntries(selected, selectedPairs, resolvedEntries, id, durableOrderedIds.Count(x => x == id) > 1);
            }

            if (template is null && !isUnprovisioned && selected.Count == 0)
            {
                AppendFallbackLeafComponents(selected, selectedPairs, leafTerraformComponents);
            }

            return true;
        }

        private bool TryResolveEntriesForComponent(
            int environmentId,
            int componentId,
            EnvironmentTemplateApiModel? template,
            List<(ProjectApiModel Project, ComponentApiModel Component)> candidatesForId,
            out List<(ProjectApiModel Project, ComponentApiModel Component)> resolvedEntries)
        {
            var appliedProjects = _requestsPersistentSource.GetProvisionedProjectsForComponent(environmentId, componentId);
            if (appliedProjects.Count == 0)
            {
                var preferred = candidatesForId.FirstOrDefault(entry => entry.Project.ProjectId == template?.ProjectId);
                resolvedEntries = new List<(ProjectApiModel Project, ComponentApiModel Component)>
                {
                    preferred.Project is not null ? preferred : candidatesForId[0]
                };
                return true;
            }

            resolvedEntries = new List<(ProjectApiModel Project, ComponentApiModel Component)>();
            foreach (var appliedProject in appliedProjects)
            {
                var match = candidatesForId.FirstOrDefault(entry =>
                    string.Equals(entry.Project.ProjectName, appliedProject, StringComparison.OrdinalIgnoreCase));
                if (match.Project is null)
                {
                    return false;
                }

                resolvedEntries.Add(match);
            }

            return true;
        }

        private static void AppendSelectedEntries(
            List<(ProjectApiModel Project, ComponentApiModel Component)> selected,
            HashSet<(int ProjectId, int ComponentId)> selectedPairs,
            List<(ProjectApiModel Project, ComponentApiModel Component)> resolvedEntries,
            int componentId,
            bool takeSingleOccurrence)
        {
            foreach (var entry in resolvedEntries)
            {
                if (!selectedPairs.Add((entry.Project.ProjectId, componentId)))
                {
                    continue;
                }

                selected.Add(entry);
                if (takeSingleOccurrence)
                {
                    break;
                }
            }
        }

        private static void AppendFallbackLeafComponents(
            List<(ProjectApiModel Project, ComponentApiModel Component)> selected,
            HashSet<(int ProjectId, int ComponentId)> selectedPairs,
            List<(ProjectApiModel Project, ComponentApiModel Component)> leafTerraformComponents)
        {
            foreach (var entry in leafTerraformComponents.Where(e => e.Component.IsEnabled != false))
            {
                if (!entry.Component.ComponentId.HasValue)
                {
                    selected.Add(entry);
                    continue;
                }

                if (selectedPairs.Add((entry.Project.ProjectId, entry.Component.ComponentId.Value)))
                {
                    selected.Add(entry);
                }
            }
        }

        private List<EphemeralTeardownBatch> BuildReverseOrderBatches(
            string environmentName,
            List<(ProjectApiModel Project, ComponentApiModel Component)> selected)
        {
            var batches = new List<(ProjectApiModel Project, List<ComponentApiModel> Components)>();
            string? currentBatchBuildIdentity = null;

            for (var i = selected.Count - 1; i >= 0; i--)
            {
                var entry = selected[i];
                var entryBuildIdentity = ResolveDestroyBuildIdentity(environmentName, entry.Project.ProjectName, entry.Component);
                if (CanMergeIntoLastBatch(batches, entry.Project.ProjectId, currentBatchBuildIdentity, entryBuildIdentity))
                {
                    batches[^1].Components.Add(entry.Component);
                    currentBatchBuildIdentity = entryBuildIdentity ?? currentBatchBuildIdentity;
                }
                else
                {
                    batches.Add((entry.Project, new List<ComponentApiModel> { entry.Component }));
                    currentBatchBuildIdentity = entryBuildIdentity;
                }
            }

            return batches
                .Select(b => new EphemeralTeardownBatch(b.Project, b.Components))
                .ToList();
        }

        private static bool CanMergeIntoLastBatch(
            List<(ProjectApiModel Project, List<ComponentApiModel> Components)> batches,
            int projectId,
            string? currentBatchBuildIdentity,
            string? entryBuildIdentity)
        {
            return batches.Count > 0
                && batches[^1].Project.ProjectId == projectId
                && string.Equals(
                    currentBatchBuildIdentity ?? entryBuildIdentity,
                    entryBuildIdentity ?? currentBatchBuildIdentity,
                    StringComparison.OrdinalIgnoreCase);
        }

        private string? ResolveDestroyBuildIdentity(
            string environmentName,
            string projectName,
            ComponentApiModel component)
        {
            if (component.TerraformSourceType == TerraformSourceType.Catalog)
            {
                return null;
            }

            var prior = _requestsPersistentSource.GetLatestAppliedRequestForEnvironment(
                environmentName,
                projectName,
                component.ComponentId);
            return prior is null
                ? null
                : $"{prior.BuildUri}|{prior.DropLocation}|{prior.BuildNumber}";
        }

        private static IEnumerable<ComponentApiModel> FlattenComponents(IEnumerable<ComponentApiModel> components)
        {
            foreach (var comp in components)
            {
                yield return comp;
                if (comp.Children is { Count: > 0 })
                {
                    foreach (var child in FlattenComponents(comp.Children))
                    {
                        yield return child;
                    }
                }
            }
        }

        private static bool IsLeafTerraformComponent(ComponentApiModel component)
        {
            return component.ComponentType == ComponentType.Terraform
                && (component.Children is null || !component.Children.Any());
        }
    }
}
