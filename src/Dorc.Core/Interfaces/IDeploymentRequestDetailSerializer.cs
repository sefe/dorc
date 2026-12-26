namespace Dorc.Core.Interfaces
{
    public interface IDeploymentRequestDetailSerializer
    {
        string Serialize(DeploymentRequestDetail requestDetail);
        DeploymentRequestDetail Deserialize(string xml);
    }
}
