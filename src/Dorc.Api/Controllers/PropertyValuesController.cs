using Dorc.Api.Interfaces;
using Dorc.Api.Properties;
using Dorc.Api.Services;
using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;
using Dorc.Core;
using Dorc.Core.Interfaces;
using Dorc.Core.VariableResolution;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Swashbuckle.AspNetCore.Annotations;
using System.Text;

namespace Dorc.Api.Controllers
{
    [Authorize]
    [ApiController]
    [Route("[controller]")]
    [Route("api/[controller]")]
    public class PropertyValuesController : ControllerBase
    {
        private readonly IScopedPropertyValueEditor _scopedPropertyValueEditor;
        private readonly IPropertyValuesPersistentSource _propertyValuesPersistentSource;
        private readonly IVariableResolver _variableResolver;
        private readonly IEnvironmentsPersistentSource _environmentsPersistentSource;
        private readonly IVariableScopeOptionsResolver _variableScopeOptionsResolver;
        private readonly ISecurityPrivilegesChecker _securityPrivilegesChecker;
        private readonly IActiveDirectorySearcher _directorySearcher;
        private readonly ILogger<PropertyValuesController> _logger;

        public PropertyValuesController(IScopedPropertyValueEditor scopedPropertyValueEditor,
            IPropertyValuesPersistentSource propertyValuesPersistentSource,
            [FromKeyedServices("VariableResolver")] IVariableResolver variableResolver,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IVariableScopeOptionsResolver variableScopeOptionsResolver,
            ISecurityPrivilegesChecker securityPrivilegesChecker,
            IDirectorySearcherFactory directorySearcherFactory,
            ILogger<PropertyValuesController> logger)
        {
            _variableScopeOptionsResolver = variableScopeOptionsResolver;
            _environmentsPersistentSource = environmentsPersistentSource;
            _variableResolver = variableResolver;
            _propertyValuesPersistentSource = propertyValuesPersistentSource;
            _scopedPropertyValueEditor = scopedPropertyValueEditor;
            _securityPrivilegesChecker = securityPrivilegesChecker;
            _directorySearcher = directorySearcherFactory.GetEntraSearcher();
            _logger = logger;
        }

        /// <summary>
        /// Get property value scope options
        /// </summary>
        /// <param name="propertyValueScope"></param>
        /// <returns></returns>
        [HttpGet]
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(List<PropertyValueScopeOptionApiModel>))]
        [Route("ScopeOptions")]
        public IActionResult GetScopeOptions(string? propertyValueScope)
        {
            _propertyValuesPersistentSource.AddFilter(PropertyValueFilterTypes.EnvironmentPropertyFilterType, propertyValueScope);
            _variableResolver.SetPropertyValue(PropertyValueScopeOptionsFixed.EnvironmentName, propertyValueScope);
            var environment = _environmentsPersistentSource.GetEnvironment(propertyValueScope, User);
            if (environment is not null)
            {
                EnrichEnvironmentOwnerEmails(environment);
                try
                {
                    _variableScopeOptionsResolver.SetPropertyValues(_variableResolver, environment);
                }
                catch (InvalidOperationException ex)
                {
                    _logger.LogWarning(ex,
                        "Unable to resolve scope options for environment ID {EnvironmentId}.",
                        environment.EnvironmentId);
                    return BadRequest(ex.Message);
                }
            }

            var props = _variableResolver.LocalProperties();

            if (props == null)
            {
                return NotFound();
            }

            List<PropertyValueScopeOptionApiModel> output = props.Where(FilterOutNullAndEmpty)
                .Select(model => new PropertyValueScopeOptionApiModel
                {
                    ValueFilterScope = propertyValueScope,
                    ValueOption = "$" + model.Key + "$",
                    SampleResolvedValue = model.Value.Value
                }).ToList();

            return Ok(output);
        }

        private void EnrichEnvironmentOwnerEmails(EnvironmentApiModel environment)
        {
            try
            {
                var ownerIds = _environmentsPersistentSource.GetEnvironmentOwnerIds(environment.EnvironmentId);
                if (ownerIds.Count == 0)
                    return;

                var emails = new List<string>();
                foreach (var ownerId in ownerIds)
                {
                    try
                    {
                        var ownerData = _directorySearcher.GetUserDataById(ownerId);
                        if (!string.IsNullOrEmpty(ownerData?.Email))
                        {
                            emails.Add(ownerData.Email);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to resolve owner email for owner ID '{OwnerId}' in '{EnvironmentName}'",
                            ownerId, environment.EnvironmentName);
                    }
                }

                if (emails.Count > 0)
                {
                    environment.Details!.EnvironmentOwnerEmails = emails;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to resolve owner emails for '{EnvironmentName}'",
                    environment.EnvironmentName);
            }
        }

        private bool FilterOutNullAndEmpty(KeyValuePair<string, VariableValue> arg)
        {
            if (arg.Value == null)
                return false;

            if (!(arg.Value.Value is string str))
                return true;

            return string.Empty != str;
        }

        /// <summary>
        /// Get property values
        /// </summary>
        /// <param name="propertyName"></param>
        /// <param name="environmentName"></param>
        /// <returns></returns>
        [Produces(typeof(IQueryable<PropertyValueDto>))]
        [HttpGet]
        public IActionResult GetPropertyValues(string propertyName = null, string environmentName = null)
        {
            try
            {
                bool? environmentCanReadSecrets = null;
                if (!string.IsNullOrWhiteSpace(environmentName))
                {
                    if (!_environmentsPersistentSource.EnvironmentExists(environmentName))
                        return StatusCode(StatusCodes.Status400BadRequest,
                            $"'environmentName' must include a valid environment name, '{environmentName}' not located");

                    environmentCanReadSecrets = _securityPrivilegesChecker.CanReadSecrets(User, environmentName);
                }

                var propertyValues = _scopedPropertyValueEditor.GetPropertyValues(propertyName, environmentName,
                    User)
                    .OrderBy(pv => !string.IsNullOrEmpty(pv.PropertyValueFilter))
                    .ThenBy(pv => pv.PropertyValueFilter)
                    .ToArray();
                if (!propertyValues.Any())
                {
                    return NotFound();
                }

                if (environmentCanReadSecrets.HasValue)
                {
                    if (!environmentCanReadSecrets.Value)
                    {
                        foreach (var pv in propertyValues.Where(
                                     propertyValue => propertyValue?.Property?.Secure == true))
                        {
                            pv.Value = null;
                        }
                    }
                }
                else
                {
                    var canReadCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                    foreach (var pv in propertyValues.Where(
                                 propertyValue => propertyValue?.Property?.Secure == true))
                    {
                        var scopeName = pv.PropertyValueFilter;
                        var canReadForScope = false;
                        if (!string.IsNullOrWhiteSpace(scopeName) &&
                            !canReadCache.TryGetValue(scopeName, out canReadForScope))
                        {
                            canReadForScope = _securityPrivilegesChecker.CanReadSecrets(User, scopeName);
                            canReadCache[scopeName] = canReadForScope;
                        }

                        if (!canReadForScope)
                        {
                            pv.Value = null;
                        }
                    }
                }

                return Ok(propertyValues);
            }
            catch (NonEnoughRightsException e)
            {
                return StatusCode(StatusCodes.Status403Forbidden, e.Message);
            }
            catch (Exception e)
            {
                return StatusCode(StatusCodes.Status500InternalServerError, e.Message);
            }
        }

        /// <summary>
        /// Download non-secure property values for an environment as CSV
        /// </summary>
        /// <param name="environmentName"></param>
        /// <returns></returns>
        [HttpGet("non-secure-export")]
        public IActionResult DownloadNonSecurePropertyValues(string environmentName)
        {
            if (string.IsNullOrWhiteSpace(environmentName))
            {
                return BadRequest("environmentName is required");
            }

            try
            {
                var propertyValues = _scopedPropertyValueEditor
                    .GetPropertyValues(null, environmentName, User)
                    .Where(pv => !(pv.Property?.Secure ?? false))
                    .ToList();

                if (!propertyValues.Any())
                {
                    return NoContent();
                }

                var builder = new StringBuilder();
                builder.AppendLine("PropertyName,Value,Is Secure");

                foreach (var propertyValue in propertyValues)
                {
                    builder.AppendLine(
                        $"{EscapeCsv(propertyValue.Property?.Name ?? string.Empty)},{EscapeCsv(propertyValue.Value ?? string.Empty)},FALSE");
                }

                var bytes = Encoding.UTF8.GetBytes(builder.ToString());
                return File(bytes, "text/csv", $"{environmentName}-non-secure-variables.csv");
            }
            catch (NonEnoughRightsException e)
            {
                return StatusCode(StatusCodes.Status403Forbidden, e.Message);
            }
            catch (Exception e)
            {
                return StatusCode(StatusCodes.Status500InternalServerError, e.Message);
            }
        }

        private static string EscapeCsv(string value)
        {
            var escaped = value.Replace("\"", "\"\"");
            return escaped.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0
                ? $"\"{escaped}\""
                : escaped;
        }

        /// <summary>
        /// Edit property values
        /// </summary>
        /// <param name="propertyValuesToUpdate"></param>
        /// <returns></returns>
        [Produces(typeof(IEnumerable<Response>))]
        [HttpPut]
        public IActionResult PutPropertyValue(IEnumerable<PropertyValueDto> propertyValuesToUpdate)
        {
            return Ok(_scopedPropertyValueEditor.PutPropertyValues(propertyValuesToUpdate, User));
        }

        /// <summary>
        /// Create property values
        /// </summary>
        /// <param name="propertyValuesToCreate"></param>
        /// <returns></returns>
        [Produces(typeof(IEnumerable<Response>))]
        [HttpPost]
        public IActionResult PostPropertyValue(IEnumerable<PropertyValueDto> propertyValuesToCreate)
        {
            return Ok(_scopedPropertyValueEditor.PostPropertyValues(propertyValuesToCreate, User));
        }

        /// <summary>
        /// Delete property values
        /// </summary>
        /// <param name="propertyValuesToDelete"></param>
        /// <returns></returns>
        [Produces(typeof(IEnumerable<Response>))]
        [HttpDelete]
        public IActionResult DeletePropertyValue(IEnumerable<PropertyValueDto> propertyValuesToDelete)
        {
            return Ok(_scopedPropertyValueEditor.DeletePropertyValues(propertyValuesToDelete, User));
        }
    }
}
