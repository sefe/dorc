using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Dorc.ApiModel
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum DeploymentArtifactMode
    {
        None = 0,
        Build = 1,
        ModuleVersion = 2,
        OptionalBuild = 3
    }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum DeploymentTargetMode
    {
        ExistingEnvironment = 0,
        NewEphemeralEnvironment = 1
    }

    public sealed class DeploymentPlanStepApiModel
    {
        public int ComponentId { get; set; }
        public string ComponentName { get; set; } = string.Empty;
        public ComponentType ComponentType { get; set; } = ComponentType.PowerShell;
        public TerraformSourceType TerraformSourceType { get; set; } = TerraformSourceType.SharedFolder;
        public DeploymentArtifactMode ArtifactMode { get; set; } = DeploymentArtifactMode.OptionalBuild;
        public string CatalogTemplateName { get; set; }
        public string CatalogTemplateVersion { get; set; }
    }

    public sealed class ProjectStackProfileApiModel
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Kind { get; set; } = "Stack";
        public string Description { get; set; }
        public List<string> ComponentNames { get; set; } = new List<string>();
        public bool RequiresBuildArtifact { get; set; }
        public int? EphemeralBlueprintId { get; set; }
        public string BaseEnvironmentName { get; set; }
        public string DefaultTierName { get; set; }
        public int? DefaultTtlHours { get; set; }
    }

    public sealed class ProjectDeploymentCatalogApiModel
    {
        public int ProjectId { get; set; }
        public string ProjectName { get; set; } = string.Empty;
        public List<DeploymentPlanStepApiModel> Steps { get; set; } = new List<DeploymentPlanStepApiModel>();
        public List<ProjectStackProfileApiModel> Profiles { get; set; } = new List<ProjectStackProfileApiModel>();
    }

    public sealed class DeploymentPlanRequestApiModel
    {
        public string Project { get; set; } = string.Empty;
        public DeploymentTargetMode TargetMode { get; set; } = DeploymentTargetMode.ExistingEnvironment;

        // Existing environment target fields
        public string Environment { get; set; }
        public List<string> Components { get; set; } = new List<string>();
        public string BuildUrl { get; set; }
        public string BuildText { get; set; }
        public string BuildNum { get; set; }
        public string VstsUrl { get; set; }
        public bool? Pinned { get; set; }
        public List<RequestProperty> RequestProperties { get; set; } = new List<RequestProperty>();

        // New ephemeral environment target fields
        public int? BlueprintId { get; set; }
        public string BlueprintName { get; set; }
        public string BaseEnvironmentName { get; set; }
        public string EnvironmentName { get; set; }
        public string TierName { get; set; }
        public int? TtlHours { get; set; }
        public string Purpose { get; set; }
        public Dictionary<string, string> Parameters { get; set; }
    }

    public sealed class DeploymentPlanPreviewApiModel
    {
        public string Project { get; set; } = string.Empty;
        public DeploymentTargetMode TargetMode { get; set; }
        public string TargetSummary { get; set; } = string.Empty;
        public bool RequiresBuildArtifact { get; set; }
        public DeploymentArtifactMode EffectiveArtifactMode { get; set; }
        public List<DeploymentPlanStepApiModel> Steps { get; set; } = new List<DeploymentPlanStepApiModel>();
    }

    public sealed class DeploymentPlanResultApiModel
    {
        public DeploymentTargetMode TargetMode { get; set; }
        public int? RequestId { get; set; }
        public List<int> RequestIds { get; set; } = new List<int>();
        public int? EnvironmentId { get; set; }
        public string EnvironmentName { get; set; }
        public string Status { get; set; } = string.Empty;
        public DeploymentArtifactMode EffectiveArtifactMode { get; set; }
    }
}
