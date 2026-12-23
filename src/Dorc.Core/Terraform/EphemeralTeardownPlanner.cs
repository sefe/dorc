using System.Globalization;
using System.Xml.Linq;
using Dorc.ApiModel;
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
            var leafTeardownComponents = allComponents
                .Where(entry => IsLeafTeardownComponent(entry.Component))
                .ToList();
            var byId = allComponents
                .Where(entry => IsSupportedTeardownComponentType(entry.Component) && entry.Component.ComponentId.HasValue)
                .ToLookup(entry => entry.Component.ComponentId!.Value);

            var durableOrderedIds = _requestsPersistentSource.GetProvisionedComponentIdsForEnvironment(environment.EnvironmentId)
                ?? Array.Empty<int>();
            if (durableOrderedIds.Any(id => !byId.Contains(id)))
            {
                return new EphemeralTeardownPlan(Array.Empty<EphemeralTeardownBatch>(), true);
            }

            var isUnprovisioned = IsUnprovisioned(environment, durableOrderedIds);
            var orderedCandidateIds = BuildOrderedCandidateIds(
                environment, template, durableOrderedIds, byId, leafTeardownComponents, isUnprovisioned, includeInventoryAndStatusFallback);

            return template?.TeardownComponentIds is { Count: > 0 }
                ? ResolveExplicitTeardownPlan(
                    environment, template, durableOrderedIds, orderedCandidateIds, byId, leafTeardownComponents, isUnprovisioned)
                : ResolveImplicitTeardownPlan(
                    environment, template, durableOrderedIds, orderedCandidateIds, byId, leafTeardownComponents, isUnprovisioned);
        }

        private EphemeralTeardownPlan ResolveExplicitTeardownPlan(
            EnvironmentApiModel environment,
            EnvironmentTemplateApiModel template,
            IReadOnlyList<int> durableOrderedIds,
            IEnumerable<int> orderedCandidateIds,
            ILookup<int, (ProjectApiModel Project, ComponentApiModel Component)> byId,
            List<(ProjectApiModel Project, ComponentApiModel Component)> leafTeardownComponents,
            bool isUnprovisioned)
        {
            if (isUnprovisioned)
            {
                return new EphemeralTeardownPlan(Array.Empty<EphemeralTeardownBatch>(), false);
            }

            if (!TryBuildExplicitTeardownSequence(
                    environment.EnvironmentId, template, durableOrderedIds, orderedCandidateIds, byId,
                    leafTeardownComponents, isUnprovisioned, out var explicitExecutionOrder))
            {
                return new EphemeralTeardownPlan(Array.Empty<EphemeralTeardownBatch>(), true);
            }

            var explicitBatches = BuildOrderedBatches(environment.EnvironmentName, explicitExecutionOrder);
            return new EphemeralTeardownPlan(explicitBatches, false);
        }

        private EphemeralTeardownPlan ResolveImplicitTeardownPlan(
            EnvironmentApiModel environment,
            EnvironmentTemplateApiModel? template,
            IReadOnlyList<int> durableOrderedIds,
            IEnumerable<int> orderedCandidateIds,
            ILookup<int, (ProjectApiModel Project, ComponentApiModel Component)> byId,
            List<(ProjectApiModel Project, ComponentApiModel Component)> leafTeardownComponents,
            bool isUnprovisioned)
        {
            if (!TrySelectComponents(
                    environment.EnvironmentId, template, durableOrderedIds, orderedCandidateIds, byId,
                    leafTeardownComponents, isUnprovisioned, out var selected))
            {
                return new EphemeralTeardownPlan(Array.Empty<EphemeralTeardownBatch>(), true);
            }

            selected.Reverse();
            var batches = BuildOrderedBatches(environment.EnvironmentName, selected);
            return new EphemeralTeardownPlan(batches, false);
        }

        List<RequestProperty> IEphemeralTeardownPlanner.BuildDestroyBatchProperties(
            int environmentId,
            EphemeralTeardownBatch batch,
            IReadOnlyList<RequestProperty>? provisionedRequestProperties,
            int totalBatchCount,
            bool deleteEnvironmentOnSuccess,
            string? batchCorrelationId,
            IReadOnlyList<int>? priorSiblingDestroyRequestIds) =>
            BuildDestroyBatchProperties(
                environmentId,
                batch,
                provisionedRequestProperties,
                totalBatchCount,
                deleteEnvironmentOnSuccess,
                batchCorrelationId,
                priorSiblingDestroyRequestIds);

        void IEphemeralTeardownPlanner.BackfillSiblingDestroyRequestIds(
            IReadOnlyList<int> submittedRequestIds,
            string? batchCorrelationId) =>
            BackfillSiblingDestroyRequestIds(_requestsPersistentSource, submittedRequestIds, batchCorrelationId);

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
                PropertyName = TerraformDestroyOperationConstants.EphemeralOperationPropertyName,
                PropertyValue = TerraformDestroyOperationConstants.EphemeralOperationDestroyValue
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
            if (!component.ComponentId.HasValue || !IsSupportedTeardownComponentType(component))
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
            List<(ProjectApiModel Project, ComponentApiModel Component)> leafTeardownComponents)
        {
            foreach (var entry in leafTeardownComponents.Where(
                e => e.Component.ComponentType == ComponentType.Terraform && e.Component.IsEnabled != false))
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

        private bool TryBuildExplicitTeardownSequence(
            int environmentId,
            EnvironmentTemplateApiModel template,
            IReadOnlyList<int> durableOrderedIds,
            IEnumerable<int> orderedCandidateIds,
            ILookup<int, (ProjectApiModel Project, ComponentApiModel Component)> byId,
            List<(ProjectApiModel Project, ComponentApiModel Component)> leafTeardownComponents,
            bool isUnprovisioned,
            out List<(ProjectApiModel Project, ComponentApiModel Component)> executionOrder)
        {
            executionOrder = new List<(ProjectApiModel Project, ComponentApiModel Component)>();
            var selectedPairs = new HashSet<(int ProjectId, int ComponentId)>();
            var explicitTeardownIds = new HashSet<int>();

            if (!TryAppendExplicitTeardownComponents(
                    environmentId, template, byId, executionOrder, selectedPairs, explicitTeardownIds))
            {
                return false;
            }

            if (!TrySelectComponents(
                    environmentId, template, durableOrderedIds, orderedCandidateIds, byId,
                    leafTeardownComponents, isUnprovisioned, out var provisionedSelected))
            {
                return false;
            }

            AppendRemainingProvisionedTerraformComponents(
                provisionedSelected, explicitTeardownIds, selectedPairs, executionOrder);
            return true;
        }

        private bool TryAppendExplicitTeardownComponents(
            int environmentId,
            EnvironmentTemplateApiModel template,
            ILookup<int, (ProjectApiModel Project, ComponentApiModel Component)> byId,
            List<(ProjectApiModel Project, ComponentApiModel Component)> executionOrder,
            HashSet<(int ProjectId, int ComponentId)> selectedPairs,
            HashSet<int> explicitTeardownIds)
        {
            foreach (var id in template.TeardownComponentIds)
            {
                var leafCandidates = byId[id]
                    .Where(entry => IsLeafTeardownComponent(entry.Component) && entry.Component.IsEnabled != false)
                    .ToList();
                if (leafCandidates.Count == 0)
                {
                    return false;
                }

                if (!TryResolveEntriesForComponent(environmentId, id, template, leafCandidates, out var resolvedEntries))
                {
                    return false;
                }

                explicitTeardownIds.Add(id);
                AppendSelectedEntries(executionOrder, selectedPairs, resolvedEntries, id, takeSingleOccurrence: false);
            }

            return true;
        }

        private static void AppendRemainingProvisionedTerraformComponents(
            List<(ProjectApiModel Project, ComponentApiModel Component)> provisionedSelected,
            HashSet<int> explicitTeardownIds,
            HashSet<(int ProjectId, int ComponentId)> selectedPairs,
            List<(ProjectApiModel Project, ComponentApiModel Component)> executionOrder)
        {
            for (var i = provisionedSelected.Count - 1; i >= 0; i--)
            {
                var entry = provisionedSelected[i];
                if (entry.Component.ComponentType != ComponentType.Terraform || !entry.Component.ComponentId.HasValue)
                {
                    continue;
                }

                var componentId = entry.Component.ComponentId.Value;
                if (explicitTeardownIds.Contains(componentId) || !selectedPairs.Add((entry.Project.ProjectId, componentId)))
                {
                    continue;
                }

                executionOrder.Add(entry);
            }
        }

        private List<EphemeralTeardownBatch> BuildOrderedBatches(
            string environmentName,
            List<(ProjectApiModel Project, ComponentApiModel Component)> executionOrdered)
        {
            var batches = new List<(ProjectApiModel Project, List<ComponentApiModel> Components)>();
            string? currentBatchBuildIdentity = null;

            foreach (var entry in executionOrdered)
            {
                var entryBuildIdentity = ResolveDestroyBuildIdentity(environmentName, entry.Project.ProjectName, entry.Component);
                if (CanMergeIntoLastBatch(
                        batches,
                        entry.Project.ProjectId,
                        entry.Component.ComponentType,
                        currentBatchBuildIdentity,
                        entryBuildIdentity))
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
            ComponentType componentType,
            string? currentBatchBuildIdentity,
            string? entryBuildIdentity)
        {
            return batches.Count > 0
                && batches[^1].Project.ProjectId == projectId
                && batches[^1].Components[0].ComponentType == componentType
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
            if (component.ComponentType == ComponentType.Terraform &&
                component.TerraformSourceType == TerraformSourceType.Catalog)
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

        private static bool IsSupportedTeardownComponentType(ComponentApiModel component)
        {
            return component.ComponentType == ComponentType.Terraform
                || component.ComponentType == ComponentType.PowerShell;
        }

        private static bool IsLeafTeardownComponent(ComponentApiModel component)
        {
            return IsSupportedTeardownComponentType(component)
                && (component.Children is null || !component.Children.Any());
        }
    }
}
