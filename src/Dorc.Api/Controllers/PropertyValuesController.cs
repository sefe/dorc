using Dorc.Api.Interfaces;
using Dorc.Api.Properties;
using Dorc.Api.Services;
using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;
using Dorc.Core;
using Dorc.Core.Configuration;
using Dorc.Core.Interfaces;
using Dorc.Core.VariableResolution;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Swashbuckle.AspNetCore.Annotations;
using System.Diagnostics;
using System.Text;

namespace Dorc.Api.Controllers
{
    [Authorize]
    [ApiController]
    [Route("[controller]")]
    [Route("api/[controller]")]
    public class PropertyValuesController : ControllerBase
    {
        private const long MaxResolvePreviewRequestBytes = 131_072;
        private static readonly TimeSpan OwnerEmailCacheTtl = TimeSpan.FromSeconds(60);

        private readonly IScopedPropertyValueEditor _scopedPropertyValueEditor;
        private readonly IPropertyValuesPersistentSource _propertyValuesPersistentSource;
        private readonly IVariableResolver _variableResolver;
        private readonly IEnvironmentsPersistentSource _environmentsPersistentSource;
        private readonly IVariableScopeOptionsResolver _variableScopeOptionsResolver;
        private readonly IPropertyResolutionTracer _propertyResolutionTracer;
        private readonly IVariableDependencyFinder _variableDependencyFinder;
        private readonly IVariablePreviewAuthorizer _variablePreviewAuthorizer;
        private readonly IConfigurationSettings? _configurationSettings;
        private readonly IPreviewSnapshotCache? _previewSnapshotCache;
        private readonly Dorc.PersistentData.IRolePrivilegesChecker? _rolePrivilegesChecker;
        private readonly IActiveDirectorySearcher _directorySearcher;
        private readonly ILogger<PropertyValuesController> _logger;

        public PropertyValuesController(IScopedPropertyValueEditor scopedPropertyValueEditor,
            IPropertyValuesPersistentSource propertyValuesPersistentSource,
            [FromKeyedServices("VariableResolver")] IVariableResolver variableResolver,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IVariableScopeOptionsResolver variableScopeOptionsResolver,
            IDirectorySearcherFactory directorySearcherFactory,
            ILogger<PropertyValuesController> logger,
            IPropertyResolutionTracer propertyResolutionTracer,
            IVariableDependencyFinder variableDependencyFinder,
            IVariablePreviewAuthorizer variablePreviewAuthorizer,
            IConfigurationSettings? configurationSettings = null,
            IPreviewSnapshotCache? previewSnapshotCache = null,
            Dorc.PersistentData.IRolePrivilegesChecker? rolePrivilegesChecker = null)
        {
            _variableScopeOptionsResolver = variableScopeOptionsResolver;
            _environmentsPersistentSource = environmentsPersistentSource;
            _variableResolver = variableResolver;
            _propertyValuesPersistentSource = propertyValuesPersistentSource;
            _scopedPropertyValueEditor = scopedPropertyValueEditor;
            _directorySearcher = directorySearcherFactory.GetEntraSearcher();
            _logger = logger;
            _propertyResolutionTracer = propertyResolutionTracer;
            _variableDependencyFinder = variableDependencyFinder;
            _variablePreviewAuthorizer = variablePreviewAuthorizer;
            _configurationSettings = configurationSettings;
            _previewSnapshotCache = previewSnapshotCache;
            _rolePrivilegesChecker = rolePrivilegesChecker;
        }

        /// <summary>
        /// Get property value scope options (preserves legacy response shape)
        /// </summary>
        /// <param name="propertyValueScope"></param>
        /// <returns></returns>
        [HttpGet]
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(List<PropertyValueScopeOptionApiModel>))]
        [SwaggerResponse(StatusCodes.Status400BadRequest)]
        [SwaggerResponse(StatusCodes.Status403Forbidden)]
        [Route("ScopeOptions")]
        public IActionResult GetScopeOptions(string? propertyValueScope)
        {
            _propertyValuesPersistentSource.AddFilter(PropertyValueFilterTypes.EnvironmentPropertyFilterType, propertyValueScope);
            _variableResolver.SetPropertyValue(PropertyValueScopeOptionsFixed.EnvironmentName, propertyValueScope);
            var environment = _environmentsPersistentSource.GetEnvironment(propertyValueScope, User);
            if (environment is not null)
            {
                if (!_variablePreviewAuthorizer.CanAccessEnvironmentForPreview(User, environment))
                {
                    return StatusCode(StatusCodes.Status403Forbidden);
                }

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

            var props = _variableResolver.RawLocalProperties();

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

        /// <summary>
        /// Get typed scope option descriptors (including tag tokens, placeholders, and collision diagnostics)
        /// </summary>
        /// <param name="propertyValueScope"></param>
        /// <returns></returns>
        [HttpGet]
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(List<ScopeOptionDescriptorApiModel>))]
        [SwaggerResponse(StatusCodes.Status400BadRequest)]
        [SwaggerResponse(StatusCodes.Status403Forbidden)]
        [SwaggerResponse(StatusCodes.Status429TooManyRequests)]
        [Route("ScopeOptionDescriptors")]
        public IActionResult GetScopeOptionDescriptors(string? propertyValueScope)
        {
            if (!_variablePreviewAuthorizer.TryAcquirePreviewPermit(User))
            {
                return StatusCode(StatusCodes.Status429TooManyRequests, "Preview rate limit exceeded.");
            }

            var cancellationToken = HttpContext?.RequestAborted ?? CancellationToken.None;

            if (string.IsNullOrWhiteSpace(propertyValueScope))
            {
                var isAdmin = _rolePrivilegesChecker?.IsAdmin(User) ?? User?.IsInRole("Admin") ?? false;
                var principalKey = PreviewSnapshotCache.BuildGlobalPrincipalCacheKey(User, isAdmin);
                var cacheKey = principalKey != null ? $"globalScopeDescriptors|{principalKey}" : null;
                if (cacheKey != null &&
                    _previewSnapshotCache != null &&
                    _previewSnapshotCache.TryGet<List<ScopeOptionDescriptorApiModel>>(cacheKey, out var cached) &&
                    cached != null)
                {
                    return Ok(cached);
                }

                var cacheVersion = _previewSnapshotCache?.Version ?? 0;
                var descriptors = (_variableScopeOptionsResolver is VariableScopeOptionsResolver concreteResolver
                    ? concreteResolver.GetGlobalScopeOptionDescriptors(User!, cancellationToken)
                    : _variableScopeOptionsResolver.GetGlobalScopeOptionDescriptors(User!)).ToList();

                if (cacheKey != null)
                {
                    _previewSnapshotCache?.SetIfVersion(cacheKey, descriptors, TimeSpan.FromSeconds(30), cacheVersion);
                }
                return Ok(descriptors);
            }

            var envName = propertyValueScope.Trim();
            if (!_environmentsPersistentSource.EnvironmentExists(envName))
            {
                return BadRequest($"Environment '{envName}' does not exist");
            }

            var environment = _environmentsPersistentSource.GetEnvironment(envName, User);
            if (!_variablePreviewAuthorizer.CanAccessEnvironmentForPreview(User, environment))
            {
                return StatusCode(StatusCodes.Status403Forbidden);
            }

            EnrichEnvironmentOwnerEmails(environment!);
            var envDescriptors = new List<ScopeOptionDescriptorApiModel>();
            try
            {
                _variableResolver.SetPropertyValue(PropertyValueScopeOptionsFixed.EnvironmentName, envName);
                _variableScopeOptionsResolver.SetPropertyValues(_variableResolver, environment!);
            }
            catch (InvalidOperationException ex)
            {
                envDescriptors.Add(new ScopeOptionDescriptorApiModel
                {
                    TokenName = envName,
                    ValueOption = "$" + envName + "$",
                    Kind = ScopeOptionDescriptorKind.Collision,
                    Category = "Scope",
                    HasCollision = true,
                    CollisionDiagnostic = ex.Message
                });
                return Ok(envDescriptors);
            }

            var props = _variableResolver.RawLocalProperties();
            if (props != null)
            {
                foreach (var kvp in props.Where(FilterOutNullAndEmpty))
                {
                    var sampleValue = kvp.Value.Value switch
                    {
                        string[] arr => string.Join(", ", arr),
                        IEnumerable<string> seq => string.Join(", ", seq),
                        var other => other?.ToString()
                    };

                    envDescriptors.Add(new ScopeOptionDescriptorApiModel
                    {
                        TokenName = kvp.Key,
                        ValueOption = "$" + kvp.Key + "$",
                        Kind = ScopeOptionDescriptorKind.EnvironmentValue,
                        Category = "Environment",
                        SampleValue = sampleValue
                    });
                }
            }

            return Ok(envDescriptors);
        }

        private void EnrichEnvironmentOwnerEmails(EnvironmentApiModel environment)
        {
            try
            {
                var cacheKey = $"env:{environment.EnvironmentName}|ownerEmails";
                if (_previewSnapshotCache != null &&
                    _previewSnapshotCache.TryGet<List<string>>(cacheKey, out var cachedEmails) &&
                    cachedEmails != null)
                {
                    if (cachedEmails.Count > 0 && environment.Details != null)
                    {
                        environment.Details.EnvironmentOwnerEmails = cachedEmails;
                    }

                    return;
                }

                var cacheVersion = _previewSnapshotCache?.Version ?? 0;
                var ownerIds = _environmentsPersistentSource.GetEnvironmentOwnerIds(environment.EnvironmentId);
                if (ownerIds.Count == 0)
                {
                    _previewSnapshotCache?.SetIfVersion(cacheKey, new List<string>(), OwnerEmailCacheTtl, cacheVersion);
                    return;
                }

                var emails = new List<string>();
                var hadLookupFailure = false;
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
                        hadLookupFailure = true;
                        _logger.LogWarning(ex, "Failed to resolve owner email for owner ID '{OwnerId}' in '{EnvironmentName}'",
                            ownerId, environment.EnvironmentName);
                    }
                }

                if (!hadLookupFailure)
                {
                    _previewSnapshotCache?.SetIfVersion(cacheKey, emails, OwnerEmailCacheTtl, cacheVersion);
                }

                if (emails.Count > 0 && environment.Details != null)
                {
                    environment.Details.EnvironmentOwnerEmails = emails;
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
            if (string.IsNullOrWhiteSpace(arg.Key))
                return false;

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
                var propertyValues = _scopedPropertyValueEditor.GetPropertyValues(propertyName, environmentName,
                    User)
                    .OrderBy(pv => !string.IsNullOrEmpty(pv.PropertyValueFilter))
                    .ThenBy(pv => pv.PropertyValueFilter)
                    .ToArray();
                if (!propertyValues.Any())
                {
                    return NotFound();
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

        /// <summary>
        /// Resolve property values and provenance trace for contextual preview without executing dynamic expressions
        /// </summary>
        /// <param name="request"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        [RequestSizeLimit(MaxResolvePreviewRequestBytes)]
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(List<PropertyResolutionTraceApiModel>))]
        [SwaggerResponse(StatusCodes.Status400BadRequest)]
        [SwaggerResponse(StatusCodes.Status403Forbidden)]
        [SwaggerResponse(StatusCodes.Status404NotFound)]
        [SwaggerResponse(StatusCodes.Status429TooManyRequests)]
        [HttpPost("ResolvePreview")]
        public async Task<IActionResult> ResolvePreview(
            [FromBody] PropertyResolutionPreviewRequestApiModel request,
            CancellationToken cancellationToken = default)
        {
            if (_configurationSettings != null && !_configurationSettings.GetVariablePreviewEnabled())
            {
                return NotFound("Variable preview is disabled.");
            }

            if (request == null)
            {
                return BadRequest("request is required");
            }

            if (request.PropertyNames != null &&
                request.PropertyNames.Count > PropertyResolutionTracer.MaxRequestedProperties)
            {
                return BadRequest(
                    $"PropertyNames cannot exceed {PropertyResolutionTracer.MaxRequestedProperties} entries.");
            }

            if (request.RequestOverrides != null)
            {
                if (request.RequestOverrides.Count > PropertyResolutionTracer.MaxRequestOverrides)
                {
                    return BadRequest(
                        $"RequestOverrides cannot exceed {PropertyResolutionTracer.MaxRequestOverrides} entries.");
                }

                foreach (var ov in request.RequestOverrides)
                {
                    if (ov == null)
                    {
                        return BadRequest("RequestOverrides cannot contain null entries.");
                    }

                    if (ov.PropertyValue != null &&
                        ov.PropertyValue.Length > PropertyResolutionTracer.MaxOverrideValueLength)
                    {
                        return BadRequest(
                            $"RequestOverride value length cannot exceed {PropertyResolutionTracer.MaxOverrideValueLength} characters.");
                    }
                }
            }

            if (!_variablePreviewAuthorizer.TryAcquirePreviewPermit(User))
            {
                return StatusCode(StatusCodes.Status429TooManyRequests, "Preview rate limit exceeded.");
            }

            var stopwatch = Stopwatch.StartNew();
            EnvironmentApiModel? environment = null;
            if (!string.IsNullOrWhiteSpace(request.EnvironmentName))
            {
                var envName = request.EnvironmentName.Trim();
                if (!_environmentsPersistentSource.EnvironmentExists(envName))
                {
                    return BadRequest($"Environment '{envName}' does not exist");
                }

                environment = _environmentsPersistentSource.GetEnvironment(envName, User);
                if (!_variablePreviewAuthorizer.CanAccessEnvironmentForPreview(User, environment))
                {
                    return StatusCode(StatusCodes.Status403Forbidden);
                }

                EnrichEnvironmentOwnerEmails(environment!);
            }

            var traces = await Task.Run(
                () => _propertyResolutionTracer.TraceProperties(request, environment, User, cancellationToken),
                cancellationToken);

            stopwatch.Stop();
            _logger.LogInformation(
                "ResolvePreview completed in {ElapsedMs}ms for {PropertyCount} requested properties ({OverrideCount} overrides, {TraceCount} traces).",
                stopwatch.ElapsedMilliseconds,
                request.PropertyNames?.Count ?? 0,
                request.RequestOverrides?.Count ?? 0,
                traces.Count);

            return Ok(traces);
        }

        /// <summary>
        /// Get dependent non-secure property values that reference the specified existing property name ("Where Used")
        /// </summary>
        /// <param name="propertyName"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        [SwaggerResponse(StatusCodes.Status200OK, Type = typeof(PropertyUsageResponseApiModel))]
        [SwaggerResponse(StatusCodes.Status400BadRequest)]
        [SwaggerResponse(StatusCodes.Status404NotFound)]
        [SwaggerResponse(StatusCodes.Status429TooManyRequests)]
        [HttpGet("WhereUsed")]
        public async Task<IActionResult> GetWhereUsed(
            string propertyName,
            CancellationToken cancellationToken = default)
        {
            if (_configurationSettings != null && !_configurationSettings.GetWhereUsedEnabled())
            {
                return NotFound("Where Used is disabled.");
            }

            if (string.IsNullOrWhiteSpace(propertyName))
            {
                return BadRequest("propertyName is required");
            }

            if (!_variablePreviewAuthorizer.TryAcquirePreviewPermit(User))
            {
                return StatusCode(StatusCodes.Status429TooManyRequests, "Preview rate limit exceeded.");
            }

            var stopwatch = Stopwatch.StartNew();
            var lookup = await Task.Run(
                () => _variableDependencyFinder.FindDependents(propertyName, User, cancellationToken),
                cancellationToken);
            stopwatch.Stop();

            if (!lookup.PropertyExists)
            {
                return NotFound($"Property '{propertyName.Trim()}' does not exist");
            }

            var sanitizedPropertyName = propertyName.Trim().Replace("\r", string.Empty).Replace("\n", string.Empty);
            _logger.LogInformation(
                "WhereUsed completed in {ElapsedMs}ms for property '{PropertyName}' ({ItemCount} references, IsComplete={IsComplete}).",
                stopwatch.ElapsedMilliseconds,
                sanitizedPropertyName,
                lookup.Response.Items.Count,
                lookup.Response.IsComplete);

            return Ok(lookup.Response);
        }
    }
}