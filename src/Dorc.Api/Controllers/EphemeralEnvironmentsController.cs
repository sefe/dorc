using Dorc.Api.Ephemeral;
using Dorc.ApiModel;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Swashbuckle.AspNetCore.Annotations;

namespace Dorc.Api.Controllers
{
    [Authorize]
    [ApiController]
    [Route("[controller]")]
    public class EphemeralEnvironmentsController : ControllerBase
    {
        private readonly IEnvironmentsPersistentSource _environmentsPersistentSource;
        private readonly IEphemeralBlueprintStore _blueprintStore;
        private readonly IEphemeralBlueprintPortability _blueprintPortability;
        private readonly IEphemeralBlueprintCapture _blueprintCapture;
        private readonly IEphemeralCatalogSchemaProvider _schemaProvider;
        private readonly IEphemeralEnvironmentProvisioner _provisioner;
        private readonly IEphemeralTeardownCoordinator _teardownCoordinator;
        private readonly IEphemeralTtlCoordinator _ttlCoordinator;

        public EphemeralEnvironmentsController(
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IEphemeralBlueprintStore blueprintStore,
            IEphemeralBlueprintPortability blueprintPortability,
            IEphemeralBlueprintCapture blueprintCapture,
            IEphemeralCatalogSchemaProvider schemaProvider,
            IEphemeralEnvironmentProvisioner provisioner,
            IEphemeralTeardownCoordinator teardownCoordinator,
            IEphemeralTtlCoordinator ttlCoordinator)
        {
            _environmentsPersistentSource = environmentsPersistentSource;
            _blueprintStore = blueprintStore;
            _blueprintPortability = blueprintPortability;
            _blueprintCapture = blueprintCapture;
            _schemaProvider = schemaProvider;
            _provisioner = provisioner;
            _teardownCoordinator = teardownCoordinator;
            _ttlCoordinator = ttlCoordinator;
        }

        [HttpGet]
        [ProducesResponseType(typeof(IEnumerable<EnvironmentApiModel>), StatusCodes.Status200OK)]
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(IEnumerable<EnvironmentApiModel>))]
        public IActionResult GetEphemeralEnvironments(
            [FromQuery] int? projectId = null,
            [FromQuery] string? state = null)
        {
            var environments = _environmentsPersistentSource.GetEphemeralEnvironments(projectId, state, User);
            return Ok(environments);
        }

        [HttpGet("templates")]
        [ProducesResponseType(typeof(IEnumerable<EnvironmentTemplateApiModel>), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(IEnumerable<EnvironmentTemplateApiModel>))]
        [SwaggerResponse(StatusCodes.Status400BadRequest)]
        [SwaggerResponse(StatusCodes.Status403Forbidden)]
        [SwaggerResponse(StatusCodes.Status404NotFound)]
        public IActionResult GetTemplates([FromQuery] int projectId)
            => _blueprintStore.GetTemplates(projectId, User).ToActionResult(this);

        [HttpGet("templates/{templateId:int}")]
        [ProducesResponseType(typeof(EnvironmentTemplateApiModel), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(EnvironmentTemplateApiModel))]
        [SwaggerResponse(StatusCodes.Status403Forbidden)]
        [SwaggerResponse(StatusCodes.Status404NotFound)]
        public IActionResult GetTemplate(int templateId)
            => _blueprintStore.GetTemplate(templateId, User).ToActionResult(this);

        [HttpPost("templates")]
        [ProducesResponseType(typeof(EnvironmentTemplateApiModel), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(EnvironmentTemplateApiModel))]
        [SwaggerResponse(StatusCodes.Status400BadRequest)]
        [SwaggerResponse(StatusCodes.Status403Forbidden)]
        [SwaggerResponse(StatusCodes.Status404NotFound)]
        public async Task<IActionResult> CreateTemplate(
            [FromBody] EnvironmentTemplateApiModel? model,
            CancellationToken cancellationToken = default)
            => (await _blueprintStore.CreateTemplateAsync(model, User, cancellationToken)).ToActionResult(this);

        [HttpPut("templates/{templateId:int}")]
        [ProducesResponseType(typeof(EnvironmentTemplateApiModel), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(EnvironmentTemplateApiModel))]
        [SwaggerResponse(StatusCodes.Status400BadRequest)]
        [SwaggerResponse(StatusCodes.Status403Forbidden)]
        [SwaggerResponse(StatusCodes.Status404NotFound)]
        public async Task<IActionResult> UpdateTemplate(
            int templateId,
            [FromBody] EnvironmentTemplateApiModel? model,
            CancellationToken cancellationToken = default)
            => (await _blueprintStore.UpdateTemplateAsync(templateId, model, User, cancellationToken)).ToActionResult(this);

        [HttpDelete("templates/{templateId:int}")]
        [ProducesResponseType(typeof(bool), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(bool))]
        [SwaggerResponse(StatusCodes.Status403Forbidden)]
        [SwaggerResponse(StatusCodes.Status404NotFound)]
        public IActionResult DeleteTemplate(int templateId)
            => _blueprintStore.DeleteTemplate(templateId, User).ToActionResult(this);

        [HttpGet("templates/schema-context")]
        [ProducesResponseType(typeof(EnvironmentBlueprintSchemaContextApiModel), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(EnvironmentBlueprintSchemaContextApiModel))]
        [SwaggerResponse(StatusCodes.Status400BadRequest)]
        [SwaggerResponse(StatusCodes.Status403Forbidden)]
        [SwaggerResponse(StatusCodes.Status404NotFound)]
        public async Task<IActionResult> GetTemplateSchemaContext(
            [FromQuery] int projectId,
            [FromQuery] int? baseEnvironmentId = null,
            CancellationToken cancellationToken = default)
            => (await _schemaProvider.GetSchemaContextAsync(projectId, baseEnvironmentId, User, cancellationToken)).ToActionResult(this);

        [HttpGet("templates/{templateId:int}/export")]
        [ProducesResponseType(typeof(EnvironmentBlueprintDefinitionApiModel), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(EnvironmentBlueprintDefinitionApiModel))]
        [SwaggerResponse(StatusCodes.Status400BadRequest)]
        [SwaggerResponse(StatusCodes.Status403Forbidden)]
        [SwaggerResponse(StatusCodes.Status404NotFound)]
        public IActionResult ExportTemplate(int templateId)
            => _blueprintPortability.ExportTemplate(templateId, User).ToActionResult(this);

        [HttpPost("templates/import")]
        [ProducesResponseType(typeof(EnvironmentBlueprintImportResponseApiModel), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(EnvironmentBlueprintImportResponseApiModel))]
        [SwaggerResponse(StatusCodes.Status400BadRequest)]
        [SwaggerResponse(StatusCodes.Status403Forbidden)]
        [SwaggerResponse(StatusCodes.Status404NotFound)]
        public async Task<IActionResult> ImportTemplates(
            [FromBody] EnvironmentBlueprintImportRequestApiModel? request,
            CancellationToken cancellationToken = default)
            => (await _blueprintPortability.ImportTemplatesAsync(request, User, cancellationToken)).ToActionResult(this);

        [HttpPost("templates/{templateId:int}/clone")]
        [ProducesResponseType(typeof(EnvironmentTemplateApiModel), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(EnvironmentTemplateApiModel))]
        [SwaggerResponse(StatusCodes.Status400BadRequest)]
        [SwaggerResponse(StatusCodes.Status403Forbidden)]
        [SwaggerResponse(StatusCodes.Status404NotFound)]
        public async Task<IActionResult> CloneTemplate(
            int templateId,
            [FromBody] EnvironmentBlueprintCloneRequestApiModel? request,
            CancellationToken cancellationToken = default)
            => (await _blueprintStore.CloneTemplateAsync(templateId, request, User, cancellationToken)).ToActionResult(this);

        [HttpPost("templates/capture-from-environment")]
        [ProducesResponseType(typeof(EnvironmentTemplateApiModel), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(EnvironmentTemplateApiModel))]
        [SwaggerResponse(StatusCodes.Status400BadRequest)]
        [SwaggerResponse(StatusCodes.Status403Forbidden)]
        [SwaggerResponse(StatusCodes.Status404NotFound)]
        public async Task<IActionResult> CaptureTemplateFromEnvironment(
            [FromBody] EnvironmentBlueprintCaptureFromEnvironmentRequestApiModel? request,
            CancellationToken cancellationToken = default)
            => (await _blueprintCapture.CaptureFromEnvironmentAsync(request, User, cancellationToken)).ToActionResult(this);

        [HttpPost("preview-tier-parameters")]
        [HttpPost("preview-parameters")]
        [ProducesResponseType(typeof(EphemeralEnvironmentTierPreviewResponseApiModel), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(EphemeralEnvironmentTierPreviewResponseApiModel))]
        [SwaggerResponse(StatusCodes.Status400BadRequest)]
        [SwaggerResponse(StatusCodes.Status403Forbidden)]
        [SwaggerResponse(StatusCodes.Status404NotFound)]
        public async Task<IActionResult> PreviewTierParameters(
            [FromBody] EphemeralEnvironmentTierPreviewRequestApiModel? request,
            CancellationToken cancellationToken = default)
            => (await _schemaProvider.PreviewTierParametersAsync(request, User, cancellationToken)).ToActionResult(this);

        [HttpPost("provision")]
        [ProducesResponseType(typeof(EphemeralEnvironmentProvisionResponseApiModel), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(EphemeralEnvironmentProvisionResponseApiModel))]
        [SwaggerResponse(StatusCodes.Status400BadRequest)]
        [SwaggerResponse(StatusCodes.Status403Forbidden)]
        [SwaggerResponse(StatusCodes.Status404NotFound)]
        [SwaggerResponse(StatusCodes.Status409Conflict)]
        public async Task<IActionResult> Provision(
            [FromBody] EphemeralEnvironmentProvisionRequestApiModel? request,
            CancellationToken cancellationToken = default)
            => (await _provisioner.ProvisionAsync(request, User, cancellationToken)).ToActionResult(this);

        [HttpPost("{environmentName}/teardown")]
        [ProducesResponseType(typeof(EphemeralEnvironmentTeardownResponseApiModel), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(EphemeralEnvironmentTeardownResponseApiModel))]
        [SwaggerResponse(StatusCodes.Status400BadRequest)]
        [SwaggerResponse(StatusCodes.Status403Forbidden)]
        [SwaggerResponse(StatusCodes.Status404NotFound)]
        [SwaggerResponse(StatusCodes.Status409Conflict)]
        public async Task<IActionResult> Teardown(
            string environmentName,
            [FromBody] EphemeralEnvironmentTeardownRequestApiModel? request = null,
            CancellationToken cancellationToken = default)
            => (await _teardownCoordinator.TeardownAsync(environmentName, request, User, cancellationToken)).ToActionResult(this);

        [HttpPost("{environmentName}/extend-ttl")]
        [ProducesResponseType(typeof(EnvironmentApiModel), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status403Forbidden)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(EnvironmentApiModel))]
        [SwaggerResponse(StatusCodes.Status400BadRequest)]
        [SwaggerResponse(StatusCodes.Status403Forbidden)]
        [SwaggerResponse(StatusCodes.Status404NotFound)]
        public IActionResult ExtendTtl(
            string environmentName,
            [FromBody] EphemeralEnvironmentExtendTtlRequestApiModel? request)
            => _ttlCoordinator.ExtendTtl(environmentName, request, User).ToActionResult(this);

        public static bool IsLikelySensitiveParameterName(string? parameterName)
            => EphemeralParameterResolver.IsLikelySensitiveParameterName(parameterName);

        internal static Dictionary<string, string?> MergeParameterOverrides(
            string? templateOverridesJson,
            IDictionary<string, string>? requestOverrides,
            string resolvedTier = "ephemeral")
            => EphemeralParameterResolver.MergeParameterOverrides(templateOverridesJson, requestOverrides, resolvedTier);

        public static string ResolveDefaultBuildText(
            ProjectApiModel project,
            string resolvedBuildUrl,
            string resolvedBuildNum)
            => EphemeralRequestSubmitter.ResolveDefaultBuildText(project, resolvedBuildUrl, resolvedBuildNum);
    }
}
