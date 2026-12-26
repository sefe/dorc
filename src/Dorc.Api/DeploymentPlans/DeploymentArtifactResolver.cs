using Dorc.ApiModel;

namespace Dorc.Api.DeploymentPlans
{
    public sealed record DeploymentPlanArtifactAssessment(
        bool RequiresBuildArtifact,
        DeploymentArtifactMode EffectiveArtifactMode,
        string? RejectionReason);

    public static class DeploymentArtifactResolver
    {
        public static DeploymentArtifactMode ResolveComponentArtifactMode(ComponentApiModel component)
        {
            ArgumentNullException.ThrowIfNull(component);

            if (component.TerraformSourceType == TerraformSourceType.Catalog)
            {
                return DeploymentArtifactMode.ModuleVersion;
            }

            if (component.ComponentType == ComponentType.PowerShell)
            {
                return DeploymentArtifactMode.OptionalBuild;
            }

            return DeploymentArtifactMode.Build;
        }

        public static DeploymentPlanStepApiModel ToStepModel(ComponentApiModel component)
        {
            ArgumentNullException.ThrowIfNull(component);

            return new DeploymentPlanStepApiModel
            {
                ComponentId = component.ComponentId ?? 0,
                ComponentName = component.ComponentName ?? string.Empty,
                ComponentType = component.ComponentType,
                TerraformSourceType = component.TerraformSourceType,
                ArtifactMode = ResolveComponentArtifactMode(component),
                CatalogTemplateName = component.TerraformTemplateName,
                CatalogTemplateVersion = component.TerraformTemplateVersion
            };
        }

        public static DeploymentPlanArtifactAssessment AssessPlan(
            IReadOnlyCollection<ComponentApiModel> components,
            bool hasBuildMetadata)
        {
            ArgumentNullException.ThrowIfNull(components);

            if (components.Count == 0)
            {
                return new DeploymentPlanArtifactAssessment(
                    RequiresBuildArtifact: true,
                    EffectiveArtifactMode: DeploymentArtifactMode.Build,
                    RejectionReason: "At least one component must be selected.");
            }

            var modes = components.Select(ResolveComponentArtifactMode).ToList();

            var unbindableCatalog = components.FirstOrDefault(c =>
                c.TerraformSourceType == TerraformSourceType.Catalog
                && (string.IsNullOrWhiteSpace(c.TerraformTemplateName)
                    || string.IsNullOrWhiteSpace(c.TerraformTemplateVersion)));
            if (unbindableCatalog != null)
            {
                return new DeploymentPlanArtifactAssessment(
                    RequiresBuildArtifact: false,
                    EffectiveArtifactMode: DeploymentArtifactMode.ModuleVersion,
                    RejectionReason: $"Catalog component '{unbindableCatalog.ComponentName}' is missing its template name or version.");
            }

            var requiresBuild = modes.Contains(DeploymentArtifactMode.Build);
            if (requiresBuild)
            {
                return new DeploymentPlanArtifactAssessment(
                    RequiresBuildArtifact: true,
                    EffectiveArtifactMode: DeploymentArtifactMode.Build,
                    RejectionReason: hasBuildMetadata
                        ? null
                        : "Selected components require a build artifact. Supply BuildUrl/BuildText and BuildNum.");
            }

            if (hasBuildMetadata)
            {
                return new DeploymentPlanArtifactAssessment(
                    RequiresBuildArtifact: false,
                    EffectiveArtifactMode: DeploymentArtifactMode.Build,
                    RejectionReason: null);
            }

            var allModuleVersions = modes.All(m => m == DeploymentArtifactMode.ModuleVersion);
            return new DeploymentPlanArtifactAssessment(
                RequiresBuildArtifact: false,
                EffectiveArtifactMode: allModuleVersions
                    ? DeploymentArtifactMode.ModuleVersion
                    : DeploymentArtifactMode.None,
                RejectionReason: null);
        }
    }
}
