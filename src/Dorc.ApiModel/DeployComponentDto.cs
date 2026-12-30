namespace Dorc.ApiModel
{
    public class DeployComponentDto
    {
        public int Id { get; set; }
        public string Name { get; set; }
        public string Description { get; set; }
        public int? ParentId { get; set; }
        public int? NumOfChildren { get; set; }
        public bool IsEnabled { set; get; }
        public ComponentType ComponentType { get; set; } = ComponentType.PowerShell;
        public TerraformSourceType TerraformSourceType { get; set; } = TerraformSourceType.SharedFolder;
        public DeploymentArtifactMode ArtifactMode { get; set; } = DeploymentArtifactMode.OptionalBuild;
        public string TerraformTemplateName { get; set; }
        public string TerraformTemplateVersion { get; set; }
    }
}
