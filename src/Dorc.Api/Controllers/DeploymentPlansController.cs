using Dorc.Api.DeploymentPlans;
using Dorc.ApiModel;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Swashbuckle.AspNetCore.Annotations;

namespace Dorc.Api.Controllers
{
    [Authorize]
    [ApiController]
    [Route("[controller]")]
    public class DeploymentPlansController : ControllerBase
    {
        private readonly IDeploymentPlanCoordinator _coordinator;

        public DeploymentPlansController(IDeploymentPlanCoordinator coordinator)
        {
            _coordinator = coordinator;
        }

        [HttpGet("project/{projectId:int}/profiles")]
        [ProducesResponseType(typeof(ProjectDeploymentCatalogApiModel), StatusCodes.Status200OK)]
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(ProjectDeploymentCatalogApiModel))]
        public IActionResult GetProjectProfiles(int projectId)
            => _coordinator.GetProjectCatalog(projectId, User).ToActionResult(this);

        [HttpPost("preview")]
        [ProducesResponseType(typeof(DeploymentPlanPreviewApiModel), StatusCodes.Status200OK)]
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(DeploymentPlanPreviewApiModel))]
        public IActionResult Preview([FromBody] DeploymentPlanRequestApiModel? request)
            => _coordinator.PreviewPlan(request, User).ToActionResult(this);

        [HttpPost]
        [ProducesResponseType(typeof(DeploymentPlanResultApiModel), StatusCodes.Status200OK)]
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(DeploymentPlanResultApiModel))]
        public async Task<IActionResult> Execute(
            [FromBody] DeploymentPlanRequestApiModel? request,
            CancellationToken cancellationToken = default)
            => (await _coordinator.ExecutePlanAsync(request, User, cancellationToken)).ToActionResult(this);
    }
}
