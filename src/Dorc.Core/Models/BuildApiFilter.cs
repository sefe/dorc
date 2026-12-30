using Microsoft.TeamFoundation.Build.WebApi;

namespace Dorc.Core.Models
{
    public class BuildApiFilter
    {
        public BuildStatus? Status { get; set; }
        public BuildResult? Result { get; set; }

        public BuildApiFilter(BuildStatus? status, BuildResult? result)
        {
            Status = status;
            Result = result;
        }
    }
}
