using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dorc.ApiModel;
using Dorc.PersistentData.Sources.Interfaces;
using Dorc.Terraform.Catalog;

namespace Dorc.Api.Ephemeral
{
    public interface IEphemeralParameterResolver
    {
        Dictionary<string, string?> GetBaseEnvironmentParameterValues(
            int componentId,
            int? baseEnvironmentId,
            ClaimsPrincipal user,
            out HashSet<string> dorcPropertyOnlyKeys);

        IReadOnlyCollection<string> CollectInheritedSharedHostNames(
            int? baseEnvironmentId,
            IEnumerable<ComponentApiModel> projectComponents,
            ClaimsPrincipal user);

        Dictionary<int, ComponentApiModel> GetProjectComponentsById(int projectId);

        List<ComponentApiModel> GetTargetComponents(
            int projectId,
            IList<int>? componentIds,
            bool allowFallbackWhenEmpty = true);

        bool AreAllTemplateComponentsValidAndEnabled(int projectId, IList<int> componentIds);

        EphemeralComponentParameterPreviewApiModel BuildComponentPreview(
            ComponentApiModel component,
            TerraformTemplateManifest manifest,
            string environmentName,
            ProjectApiModel project,
            string resolvedTier,
            IReadOnlyDictionary<string, string?> mergedOverrides,
            IReadOnlyDictionary<string, string?>? baseInputs = null,
            HashSet<string>? dorcPropertyOnlyKeys = null);

        string? ValidateResolvedComponentParameters(
            ComponentApiModel component,
            TerraformTemplateManifest manifest,
            IReadOnlyDictionary<string, string> resolvedParameters,
            IReadOnlyCollection<string>? inheritedSharedHostNames = null);
    }

    public sealed class EphemeralParameterResolver : IEphemeralParameterResolver
    {
        public const string SensitiveOverrideRejectedMessage =
            "Sensitive parameters cannot be passed as plain-text overrides; configure them as secure DOrc properties on the base environment.";

        public static readonly string[] OrderedNonProdTiers =
        {
            "ephemeral", "xx", "dv", "qa", "it", "in", "ut", "np", "pp", "ff"
        };

        private static readonly HashSet<string> AllowedNonProdTiers =
            new(OrderedNonProdTiers, StringComparer.OrdinalIgnoreCase);

        private static readonly string[] SensitiveParameterNameTokens =
        {
            "password",
            "passwd",
            "passphrase",
            "secret",
            "token",
            "api_key",
            "apikey",
            "private_key",
            "privatekey",
            "access_key",
            "account_key",
            "master_key",
            "signing_key",
            "encryption_key",
            "connection_string",
            "connectionstring",
            "credential"
        };

        private static readonly string[] PowerShellHostParameterNameTokens =
        {
            "host",
            "server",
            "vm",
            "computer",
            "fqdn",
            "endpoint",
            "hostname",
            "targetmachine"
        };

        private static readonly HashSet<string> PowerShellAutomaticAndPreferenceVariables = new(StringComparer.OrdinalIgnoreCase)
        {
            "ErrorActionPreference",
            "ConfirmPreference",
            "WhatIfPreference",
            "VerbosePreference",
            "DebugPreference",
            "ProgressPreference",
            "InformationPreference",
            "WarningPreference",
            "PSModulePath",
            "ExecutionContext",
            "Host",
            "PWD",
            "PID",
            "PSScriptRoot",
            "PSCommandPath",
            "MyInvocation",
            "Args",
            "Input",
            "OFS",
            "FormatEnumerationLimit",
            "MaximumHistoryCount",
            "NestedPromptLevel",
            "StackTrace",
            "Matches",
            "LastExitCode",
            "PSVersionTable",
            "PSCulture",
            "PSUICulture",
            "ShellId",
            "HOME",
            "NULL",
            "TRUE",
            "FALSE"
        };

        private static readonly HashSet<string> EnvironmentIdentityParameterNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "dorc_environment", "environment", "env", "environment_name",
            "environment_tier", "env_tier", "tier", "is_prod", "is_production"
        };

        private readonly IProjectsPersistentSource _projectsPersistentSource;
        private readonly IEnvironmentsPersistentSource _environmentsPersistentSource;
        private readonly IRequestsPersistentSource _requestsPersistentSource;
        private readonly IParameterValidator _parameterValidator;
        private readonly IPropertyValuesPersistentSource? _propertyValuesPersistentSource;

        public EphemeralParameterResolver(
            IProjectsPersistentSource projectsPersistentSource,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IRequestsPersistentSource requestsPersistentSource,
            IParameterValidator parameterValidator,
            IPropertyValuesPersistentSource? propertyValuesPersistentSource = null)
        {
            _projectsPersistentSource = projectsPersistentSource;
            _environmentsPersistentSource = environmentsPersistentSource;
            _requestsPersistentSource = requestsPersistentSource;
            _parameterValidator = parameterValidator;
            _propertyValuesPersistentSource = propertyValuesPersistentSource;
        }

        public static bool TryResolveNonProdTier(
            string? requestedTier,
            EnvironmentTemplateApiModel? template,
            out string resolvedTier,
            out string errorMessage)
        {
            var rawTier = !string.IsNullOrWhiteSpace(requestedTier)
                ? requestedTier.Trim()
                : !string.IsNullOrWhiteSpace(template?.DefaultTier)
                    ? template.DefaultTier.Trim()
                    : "ephemeral";

            if (EphemeralEnvironmentPolicy.IsBlockedProductionTier(rawTier))
            {
                resolvedTier = string.Empty;
                errorMessage = $"Ephemeral environments cannot use production tier '{rawTier}'.";
                return false;
            }

            var normalized = CatalogInputSuggestions.EnvironmentTier(
                new CatalogInputSuggestions.Context(
                    string.Empty,
                    EnvironmentIsProd: false,
                    BusinessVertical: null,
                    ApplicationCode: null,
                    IsEphemeral: false,
                    ExplicitTierOverride: rawTier),
                out var tierReason);

            if (!tierReason.StartsWith("From explicit tier override", StringComparison.Ordinal) ||
                !AllowedNonProdTiers.Contains(normalized))
            {
                resolvedTier = string.Empty;
                errorMessage = $"Tier '{rawTier}' is not an allowed non-production ephemeral tier.";
                return false;
            }

            resolvedTier = normalized;
            errorMessage = string.Empty;
            return true;
        }

        public static int? ResolveEffectiveBaseEnvironmentId(
            int? requestBaseEnvironmentId,
            EnvironmentTemplateApiModel? template)
        {
            if (requestBaseEnvironmentId.HasValue)
            {
                return requestBaseEnvironmentId.Value > 0 ? requestBaseEnvironmentId.Value : null;
            }

            return template?.BaseEnvironmentId;
        }

        public Dictionary<string, string?> GetBaseEnvironmentParameterValues(
            int componentId,
            int? baseEnvironmentId,
            ClaimsPrincipal user,
            out HashSet<string> dorcPropertyOnlyKeys)
        {
            dorcPropertyOnlyKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            if (!baseEnvironmentId.HasValue || baseEnvironmentId.Value <= 0)
            {
                return result;
            }

            PopulateBaseDorcProperties(baseEnvironmentId.Value, user, result, dorcPropertyOnlyKeys);
            OverlayCatalogBaseInputs(componentId, baseEnvironmentId.Value, result, dorcPropertyOnlyKeys);
            return result;
        }

        public IReadOnlyCollection<string> CollectInheritedSharedHostNames(
            int? baseEnvironmentId,
            IEnumerable<ComponentApiModel> projectComponents,
            ClaimsPrincipal user)
        {
            if (!baseEnvironmentId.HasValue || baseEnvironmentId.Value <= 0)
            {
                return Array.Empty<string>();
            }

            var hostNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var rawBaseProperties = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var unusedPropertyOnlyKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            PopulateBaseDorcProperties(baseEnvironmentId.Value, user, rawBaseProperties, unusedPropertyOnlyKeys);
            hostNames.UnionWith(ExtractInheritedSharedHostNames(rawBaseProperties));

            var baseEnv = _environmentsPersistentSource.GetEnvironment(baseEnvironmentId.Value, user)
                ?? _environmentsPersistentSource.GetEnvironment(baseEnvironmentId.Value);
            var baseEnvLabel = !string.IsNullOrWhiteSpace(baseEnv?.EnvironmentName)
                ? baseEnv.EnvironmentName
                : baseEnvironmentId.Value.ToString(CultureInfo.InvariantCulture);

            var candidateComponents = CollectBaseEnvironmentCandidateComponents(baseEnv, projectComponents);
            var seenComponentIds = new HashSet<int>();
            foreach (var component in candidateComponents)
            {
                if (!component.ComponentId.HasValue || !seenComponentIds.Add(component.ComponentId.Value))
                {
                    continue;
                }

                var catalogInputs = _requestsPersistentSource.GetCatalogEnvironmentInputs(
                    component.ComponentId.Value,
                    baseEnvironmentId.Value);
                if (catalogInputs is null || string.IsNullOrWhiteSpace(catalogInputs.InputsJson))
                {
                    continue;
                }

                try
                {
                    var deserialized = JsonSerializer.Deserialize<Dictionary<string, string?>>(catalogInputs.InputsJson);
                    if (deserialized is not null)
                    {
                        hostNames.UnionWith(ExtractInheritedSharedHostNames(deserialized));
                    }
                }
                catch (JsonException ex)
                {
                    throw new InvalidOperationException(
                        $"Corrupt persisted Terraform catalog inputs for component {component.ComponentId.Value} on base environment '{baseEnvLabel}'.",
                        ex);
                }
            }

            return hostNames;
        }

        private IEnumerable<ComponentApiModel> CollectBaseEnvironmentCandidateComponents(
            EnvironmentApiModel? baseEnv,
            IEnumerable<ComponentApiModel> projectComponents)
        {
            foreach (var component in projectComponents)
            {
                yield return component;
            }

            if (string.IsNullOrWhiteSpace(baseEnv?.EnvironmentName))
            {
                yield break;
            }

            var mappedProjects = _environmentsPersistentSource.GetMappedProjects(baseEnv.EnvironmentName)
                ?? Array.Empty<ProjectApiModel>();
            var seenProjectIds = new HashSet<int>();
            foreach (var mappedProject in mappedProjects)
            {
                if (mappedProject.ProjectId <= 0 || !seenProjectIds.Add(mappedProject.ProjectId))
                {
                    continue;
                }

                foreach (var component in GetProjectComponentsById(mappedProject.ProjectId).Values)
                {
                    yield return component;
                }
            }
        }

        public Dictionary<int, ComponentApiModel> GetProjectComponentsById(int projectId) =>
            FlattenComponents(
                    _projectsPersistentSource.GetComponentsForProject(projectId) ?? Array.Empty<ComponentApiModel>())
                .Where(c => c.ComponentId.HasValue)
                .DistinctBy(c => c.ComponentId!.Value)
                .ToDictionary(c => c.ComponentId!.Value);

        public List<ComponentApiModel> GetTargetComponents(
            int projectId,
            IList<int>? componentIds,
            bool allowFallbackWhenEmpty = true)
        {
            var allComponents = _projectsPersistentSource.GetComponentsForProject(projectId).ToList();
            if (componentIds is not { Count: > 0 })
            {
                return allowFallbackWhenEmpty
                    ? allComponents.Where(c => c.IsEnabled != false).ToList()
                    : new List<ComponentApiModel>();
            }

            var byId = allComponents
                .Where(c => c.ComponentId.HasValue)
                .ToDictionary(c => c.ComponentId!.Value);

            var ordered = new List<ComponentApiModel>();
            foreach (var id in componentIds)
            {
                if (byId.TryGetValue(id, out var component))
                {
                    ordered.Add(component);
                }
            }

            return ordered;
        }

        public bool AreAllTemplateComponentsValidAndEnabled(int projectId, IList<int> componentIds)
        {
            var byId = GetProjectComponentsById(projectId);
            return componentIds.All(id => byId.TryGetValue(id, out var comp) && comp.IsEnabled != false);
        }

        public EphemeralComponentParameterPreviewApiModel BuildComponentPreview(
            ComponentApiModel component,
            TerraformTemplateManifest manifest,
            string environmentName,
            ProjectApiModel project,
            string resolvedTier,
            IReadOnlyDictionary<string, string?> mergedOverrides,
            IReadOnlyDictionary<string, string?>? baseInputs = null,
            HashSet<string>? dorcPropertyOnlyKeys = null)
        {
            var resolvedParams = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var forcedInvariants = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var effectiveContext = new CatalogInputSuggestions.Context(
                environmentName,
                EnvironmentIsProd: false,
                project.BusinessVertical,
                project.ApplicationCode,
                IsEphemeral: true,
                ExplicitTierOverride: resolvedTier,
                ModuleName: manifest.Name,
                ComponentName: component.ComponentName);

            foreach (var parameter in manifest.Parameters)
            {
                ResolveSingleParameter(
                    component,
                    parameter,
                    effectiveContext,
                    mergedOverrides,
                    baseInputs,
                    resolvedParams,
                    forcedInvariants,
                    dorcPropertyOnlyKeys);
            }

            return new EphemeralComponentParameterPreviewApiModel
            {
                ComponentId = component.ComponentId!.Value,
                ComponentName = component.ComponentName,
                TemplateName = manifest.Name,
                IsSharedService = DetectSharedHostTarget(resolvedParams),
                ResolvedParameters = resolvedParams,
                ForcedInvariants = forcedInvariants
            };
        }

        public string? ValidateResolvedComponentParameters(
            ComponentApiModel component,
            TerraformTemplateManifest manifest,
            IReadOnlyDictionary<string, string> resolvedParameters,
            IReadOnlyCollection<string>? inheritedSharedHostNames = null)
        {
            var effectiveManifest = manifest with
            {
                Parameters = manifest.Parameters
                    .Select(p => IsLikelySensitiveParameterName(p.Name) ? p with { Sensitive = true } : p)
                    .ToList()
            };
            var nullableParams = resolvedParameters.ToDictionary(
                kvp => kvp.Key,
                kvp => (string?)kvp.Value,
                StringComparer.Ordinal);
            var validation = _parameterValidator.Validate(
                effectiveManifest,
                nullableParams,
                isEphemeral: true,
                isProd: false,
                inheritedSharedHostNames);
            var error = validation.Errors.FirstOrDefault(e => e.Kind != ParameterValidationErrorKind.Missing);
            return error is null
                ? null
                : $"Invalid parameter value for component '{component.ComponentName}': {error.Message}";
        }

        public static IReadOnlyCollection<string> ExtractInheritedSharedHostNames(
            IReadOnlyDictionary<string, string?>? baseInputs)
        {
            if (baseInputs is null || baseInputs.Count == 0)
            {
                return Array.Empty<string>();
            }

            var hostNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in baseInputs)
            {
                if (string.IsNullOrWhiteSpace(kvp.Value) || !IsSharedHostPropertyKey(kvp.Key))
                {
                    continue;
                }

                hostNames.Add(kvp.Value.Trim());
            }

            return hostNames;
        }

        private static bool IsSharedHostPropertyKey(string key) =>
            key.Equals("service_name", StringComparison.OrdinalIgnoreCase)
            || key.EndsWith("_service_name", StringComparison.OrdinalIgnoreCase)
            || key.EndsWith("ServiceName", StringComparison.OrdinalIgnoreCase)
            || key.Equals("host_name", StringComparison.OrdinalIgnoreCase)
            || key.EndsWith("_host_name", StringComparison.OrdinalIgnoreCase)
            || key.EndsWith("HostName", StringComparison.OrdinalIgnoreCase)
            || key.Equals("hostname", StringComparison.OrdinalIgnoreCase)
            || key.EndsWith("_hostname", StringComparison.OrdinalIgnoreCase)
            || key.EndsWith("_host", StringComparison.OrdinalIgnoreCase)
            || key.Equals("cluster_name", StringComparison.OrdinalIgnoreCase)
            || key.EndsWith("_cluster_name", StringComparison.OrdinalIgnoreCase);

        public static IEnumerable<ComponentApiModel> FlattenComponents(IEnumerable<ComponentApiModel> components)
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

        public static bool IsLeafTerraformComponent(ComponentApiModel component) =>
            component.ComponentType == ComponentType.Terraform
            && (component.Children is null || !component.Children.Any());

        public static bool IsCatalogTerraformComponent(ComponentApiModel component) =>
            component.ComponentType == ComponentType.Terraform
            && component.TerraformSourceType == TerraformSourceType.Catalog
            && component.ComponentId.HasValue
            && !string.IsNullOrWhiteSpace(component.TerraformTemplateName);

        public static bool IsLikelySensitiveParameterName(string? parameterName)
        {
            if (string.IsNullOrWhiteSpace(parameterName))
            {
                return false;
            }

            var colonIndex = parameterName.LastIndexOf(':');
            var unqualified = colonIndex >= 0 ? parameterName[(colonIndex + 1)..] : parameterName;
            return SensitiveParameterNameTokens.Any(token =>
                unqualified.Contains(token, StringComparison.OrdinalIgnoreCase));
        }

        public static bool IsPowerShellHostParameterName(string? parameterName)
        {
            if (string.IsNullOrWhiteSpace(parameterName))
            {
                return false;
            }

            var colonIndex = parameterName.LastIndexOf(':');
            var unqualified = colonIndex >= 0 ? parameterName[(colonIndex + 1)..] : parameterName;
            return PowerShellHostParameterNameTokens.Any(token =>
                unqualified.Contains(token, StringComparison.OrdinalIgnoreCase));
        }

        public static bool IsPowerShellAutomaticOrPreferenceVariable(string? parameterName)
        {
            if (string.IsNullOrWhiteSpace(parameterName))
            {
                return false;
            }

            var colonIndex = parameterName.LastIndexOf(':');
            var unqualified = (colonIndex >= 0 ? parameterName[(colonIndex + 1)..] : parameterName).Trim();
            return PowerShellAutomaticAndPreferenceVariables.Contains(unqualified);
        }

        public static string? ValidatePowerShellOverrides(
            IReadOnlyDictionary<string, string?> mergedOverrides,
            IReadOnlyList<(ComponentApiModel Component, TerraformTemplateManifest Manifest)> resolvedCatalogComponents,
            IReadOnlyCollection<string> inheritedSharedHostNames)
        {
            var sharedHosts = inheritedSharedHostNames
                .Where(h => !string.IsNullOrWhiteSpace(h))
                .Select(h => h.Trim())
                .ToList();

            foreach (var kvp in mergedOverrides)
            {
                var error = ValidateSinglePowerShellOverride(
                    kvp.Key,
                    kvp.Value,
                    resolvedCatalogComponents,
                    sharedHosts);
                if (error is not null)
                {
                    return error;
                }
            }

            return null;
        }

        private static string? ValidateSinglePowerShellOverride(
            string key,
            string? value,
            IReadOnlyList<(ComponentApiModel Component, TerraformTemplateManifest Manifest)> resolvedCatalogComponents,
            IReadOnlyCollection<string> sharedHosts)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return null;
            }

            if (TerraformDestroyOperationConstants.IsReservedLifecycleProperty(key))
            {
                return $"Parameter override '{key}' is a reserved DOrc lifecycle property and cannot be overridden.";
            }

            if (MatchesAnyCatalogParameter(key, resolvedCatalogComponents))
            {
                return null;
            }

            if (TargetsCatalogComponentName(key, resolvedCatalogComponents))
            {
                return $"Parameter override '{key}' does not match any target component parameter.";
            }

            if (IsPowerShellAutomaticOrPreferenceVariable(key))
            {
                return $"Parameter override '{key}' targets a reserved PowerShell automatic or preference variable and cannot be overridden.";
            }

            return IsLikelySensitiveParameterName(key)
                ? SensitiveOverrideRejectedMessage
                : ValidatePowerShellHostOverride(key, value, sharedHosts);
        }

        private static bool MatchesAnyCatalogParameter(
            string key,
            IReadOnlyList<(ComponentApiModel Component, TerraformTemplateManifest Manifest)> resolvedCatalogComponents) =>
            resolvedCatalogComponents.Any(entry =>
                entry.Manifest.Parameters.Any(p =>
                    DoesOverrideKeyTargetParameter(key, entry.Component.ComponentName, p.Name)));

        private static bool TargetsCatalogComponentName(
            string key,
            IReadOnlyList<(ComponentApiModel Component, TerraformTemplateManifest Manifest)> resolvedCatalogComponents)
        {
            var colonIndex = key.LastIndexOf(':');
            if (colonIndex <= 0)
            {
                return false;
            }

            var componentPrefix = key[..colonIndex].Trim();
            return resolvedCatalogComponents.Any(entry =>
                string.Equals(entry.Component.ComponentName, componentPrefix, StringComparison.OrdinalIgnoreCase));
        }

        private static string? ValidatePowerShellHostOverride(
            string key,
            string? value,
            IReadOnlyCollection<string> sharedHosts)
        {
            if (sharedHosts.Count == 0 ||
                !IsPowerShellHostParameterName(key) ||
                string.IsNullOrWhiteSpace(value))
            {
                return null;
            }

            var trimmedValue = value.Trim();
            return EphemeralEnvironmentPolicy.MatchesInheritedSharedHost(trimmedValue, sharedHosts)
                ? $"Parameter override '{key}' cannot target inherited shared base-environment host '{trimmedValue}'."
                : null;
        }

        public static bool DoesOverrideKeyTargetParameter(
            string overrideKey,
            string? componentName,
            string parameterName)
        {
            var colonIndex = overrideKey.LastIndexOf(':');
            return colonIndex >= 0
                ? string.Equals(overrideKey[..colonIndex], componentName, StringComparison.OrdinalIgnoreCase) &&
                  string.Equals(overrideKey[(colonIndex + 1)..], parameterName, StringComparison.OrdinalIgnoreCase)
                : string.Equals(overrideKey, parameterName, StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsTierOrEnvironmentSpecificSuggestion(
            TerraformTemplateParameter parameter,
            CatalogInputSuggestions.Context effectiveContext) =>
            EnvironmentIdentityParameterNames.Contains(parameter.Name) ||
            string.Equals(parameter.Suggest, CatalogInputSuggestions.Hints.DorcEnvironment, StringComparison.OrdinalIgnoreCase) ||
            TierSizingProfileResolver.TrySuggestForParameter(parameter, effectiveContext) is not null;

        public static string? FindUnmatchedOverrideKey(
            IDictionary<string, string>? requestOverrides,
            IReadOnlyDictionary<string, string?> mergedOverrides,
            IReadOnlyList<(ComponentApiModel Component, TerraformTemplateManifest Manifest)> resolvedCatalogComponents)
        {
            var keysToCheck = (requestOverrides?.Keys ?? Enumerable.Empty<string>())
                .Concat(mergedOverrides.Keys.Where(k => k.Contains(':')))
                .Distinct(StringComparer.OrdinalIgnoreCase);

            foreach (var key in keysToCheck)
            {
                var matched = resolvedCatalogComponents.Any(entry =>
                    entry.Manifest.Parameters.Any(p => DoesOverrideKeyTargetParameter(key, entry.Component.ComponentName, p.Name)));
                if (!matched)
                {
                    return key;
                }
            }

            return null;
        }

        public static Dictionary<string, string?> MergeParameterOverrides(
            string? templateOverridesJson,
            IDictionary<string, string>? requestOverrides,
            string resolvedTier = "ephemeral")
        {
            var merged = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            MergeTemplateJsonOverrides(templateOverridesJson, resolvedTier, merged);
            MergeRequestOverrides(requestOverrides, merged);
            return merged;
        }

        public static HashSet<string> ExtractOverrideKeys(string? templateOverridesJson)
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(templateOverridesJson))
            {
                return keys;
            }

            try
            {
                using var doc = JsonDocument.Parse(templateOverridesJson);
                ValidateOverridesRoot(doc.RootElement);

                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var nested in prop.Value.EnumerateObject())
                        {
                            keys.Add(nested.Name);
                        }
                    }
                    else
                    {
                        keys.Add(prop.Name);
                    }
                }

                return keys;
            }
            catch (JsonException ex)
            {
                throw new ArgumentException("Invalid TierParameterOverridesJson format.", ex);
            }
        }

        public static HashSet<string> ExtractOverrideTierNames(string? templateOverridesJson)
        {
            var tiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(templateOverridesJson))
            {
                return tiers;
            }

            try
            {
                using var doc = JsonDocument.Parse(templateOverridesJson);
                ValidateOverridesRoot(doc.RootElement);

                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Object)
                    {
                        tiers.Add(prop.Name);
                    }
                }

                return tiers;
            }
            catch (JsonException ex)
            {
                throw new ArgumentException("Invalid TierParameterOverridesJson format.", ex);
            }
        }

        public static string ReadPrimitiveJsonValue(JsonElement element) => element.ValueKind switch
        {
            JsonValueKind.String => element.GetString()!,
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => throw new ArgumentException("TierParameterOverridesJson values must be a scalar string, number, or boolean.")
        };

        private static void ValidateOverridesRoot(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("TierParameterOverridesJson must be a JSON object.");
            }

            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (var nested in prop.Value.EnumerateObject())
                    {
                        if (!IsScalarJsonValue(nested.Value.ValueKind))
                        {
                            throw new ArgumentException(
                                $"TierParameterOverridesJson entry '{prop.Name}.{nested.Name}' must be a scalar string, number, or boolean.");
                        }
                    }
                }
                else if (!IsScalarJsonValue(prop.Value.ValueKind))
                {
                    throw new ArgumentException(
                        $"TierParameterOverridesJson entry '{prop.Name}' must be a scalar value or a tier object.");
                }
            }
        }

        private static bool IsScalarJsonValue(JsonValueKind kind) =>
            kind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False;

        public static Dictionary<string, string> StripSensitiveParameters(
            TerraformTemplateManifest manifest,
            IReadOnlyDictionary<string, string> parameters,
            IReadOnlySet<string> excludedKeys)
        {
            var sensitiveNames = manifest.Parameters
                .Where(p => p.Sensitive)
                .Select(p => p.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var copy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in parameters)
            {
                if (!sensitiveNames.Contains(kvp.Key) &&
                    !IsLikelySensitiveParameterName(kvp.Key) &&
                    !excludedKeys.Contains(kvp.Key))
                {
                    copy[kvp.Key] = kvp.Value;
                }
            }

            return copy;
        }

        public static Dictionary<string, string> RedactSensitiveParameters(
            TerraformTemplateManifest manifest,
            IReadOnlyDictionary<string, string> parameters)
        {
            var sensitiveNames = manifest.Parameters
                .Where(p => p.Sensitive)
                .Select(p => p.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var copy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kvp in parameters)
            {
                copy[kvp.Key] = (sensitiveNames.Contains(kvp.Key) || IsLikelySensitiveParameterName(kvp.Key))
                    ? "***REDACTED***"
                    : kvp.Value;
            }

            foreach (var sensitiveName in sensitiveNames)
            {
                copy[sensitiveName] = "***REDACTED***";
            }

            return copy;
        }

        private static void ResolveSingleParameter(
            ComponentApiModel component,
            TerraformTemplateParameter parameter,
            CatalogInputSuggestions.Context effectiveContext,
            IReadOnlyDictionary<string, string?> mergedOverrides,
            IReadOnlyDictionary<string, string?>? baseInputs,
            Dictionary<string, string> resolvedParams,
            Dictionary<string, string> forcedInvariants,
            HashSet<string>? dorcPropertyOnlyKeys)
        {
            if (TierSizingProfileResolver.IsTerminationProtectionParameter(parameter.Name))
            {
                resolvedParams[parameter.Name] = "false";
                forcedInvariants[parameter.Name] = "false";
                dorcPropertyOnlyKeys?.Remove(parameter.Name);
                return;
            }

            if (parameter.Default is not null)
            {
                resolvedParams[parameter.Name] = parameter.Default;
            }

            var generalSuggestion = CatalogInputSuggestions.For(parameter, effectiveContext);
            if (generalSuggestion is not null)
            {
                resolvedParams[parameter.Name] = generalSuggestion.Value;
            }

            if (baseInputs is not null
                && baseInputs.TryGetValue(parameter.Name, out var baseValue)
                && baseValue is not null
                && !IsTierOrEnvironmentSpecificSuggestion(parameter, effectiveContext))
            {
                resolvedParams[parameter.Name] = baseValue;
            }
            else
            {
                dorcPropertyOnlyKeys?.Remove(parameter.Name);
            }

            if ((mergedOverrides.TryGetValue($"{component.ComponentName}:{parameter.Name}", out var overrideValue)
                || mergedOverrides.TryGetValue(parameter.Name, out overrideValue))
                && overrideValue is not null)
            {
                resolvedParams[parameter.Name] = overrideValue;
                dorcPropertyOnlyKeys?.Remove(parameter.Name);
            }
        }

        private static bool DetectSharedHostTarget(IReadOnlyDictionary<string, string> resolvedParams)
        {
            var hasExplicitDedicatedService =
                resolvedParams.TryGetValue("create_service", out var createService)
                && string.Equals(createService, "true", StringComparison.OrdinalIgnoreCase);
            return !hasExplicitDedicatedService
                && (string.Equals(createService, "false", StringComparison.OrdinalIgnoreCase)
                    || (resolvedParams.TryGetValue("service_name", out var serviceName)
                        && EphemeralEnvironmentPolicy.IsMultiTenantHostName(serviceName)));
        }

        private void PopulateBaseDorcProperties(
            int baseEnvironmentId,
            ClaimsPrincipal user,
            Dictionary<string, string?> result,
            HashSet<string> dorcPropertyOnlyKeys)
        {
            if (_propertyValuesPersistentSource is null)
            {
                return;
            }

            var dorcProps = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            AddNonSensitivePropertyValues(_propertyValuesPersistentSource.GetGlobalProperties(null), dorcProps);

            var ancestorChain = CollectAncestorChain(baseEnvironmentId, user);
            for (var i = ancestorChain.Count - 1; i >= 0; i--)
            {
                var envName = ancestorChain[i].EnvironmentName;
                if (!string.IsNullOrWhiteSpace(envName))
                {
                    AddNonSensitivePropertyValues(
                        _propertyValuesPersistentSource.GetEnvironmentProperties(envName, null),
                        dorcProps);
                }
            }

            foreach (var kvp in dorcProps)
            {
                var expanded = ExpandDorcPropertyValue(kvp.Value, dorcProps);
                if (expanded is not null && !expanded.Contains("$$", StringComparison.Ordinal))
                {
                    result[kvp.Key] = expanded;
                    dorcPropertyOnlyKeys.Add(kvp.Key);
                }
            }
        }

        private List<EnvironmentApiModel> CollectAncestorChain(int baseEnvironmentId, ClaimsPrincipal user)
        {
            var ancestorChain = new List<EnvironmentApiModel>();
            var visitedIds = new HashSet<int>();
            int? currentId = baseEnvironmentId;
            while (currentId.HasValue && currentId.Value > 0 && visitedIds.Add(currentId.Value))
            {
                var env = _environmentsPersistentSource.GetEnvironment(currentId.Value, user)
                    ?? _environmentsPersistentSource.GetEnvironment(currentId.Value);
                if (env is null)
                {
                    break;
                }

                ancestorChain.Add(env);
                currentId = env.ParentId;
            }

            return ancestorChain;
        }

        private static void AddNonSensitivePropertyValues(
            IEnumerable<PropertyValueDto> source,
            Dictionary<string, string?> target)
        {
            foreach (var prop in source)
            {
                if (prop.Property is { Secure: false } &&
                    !string.IsNullOrWhiteSpace(prop.Property.Name) &&
                    !IsLikelySensitiveParameterName(prop.Property.Name))
                {
                    target[prop.Property.Name] = prop.Value;
                }
            }
        }

        private void OverlayCatalogBaseInputs(
            int componentId,
            int baseEnvironmentId,
            Dictionary<string, string?> result,
            HashSet<string> dorcPropertyOnlyKeys)
        {
            var catalogInputs = _requestsPersistentSource.GetCatalogEnvironmentInputs(componentId, baseEnvironmentId);
            if (catalogInputs is null || string.IsNullOrWhiteSpace(catalogInputs.InputsJson))
            {
                return;
            }

            var deserialized = JsonSerializer.Deserialize<Dictionary<string, string?>>(catalogInputs.InputsJson);
            if (deserialized is null)
            {
                return;
            }

            foreach (var kvp in deserialized)
            {
                if (!IsLikelySensitiveParameterName(kvp.Key))
                {
                    result[kvp.Key] = kvp.Value;
                    dorcPropertyOnlyKeys.Remove(kvp.Key);
                }
            }
        }

        private static string? ExpandDorcPropertyValue(string? value, IReadOnlyDictionary<string, string?> properties)
        {
            if (string.IsNullOrEmpty(value) || !value.Contains("$$", StringComparison.Ordinal))
            {
                return value;
            }

            return Regex.Replace(value, @"\$\$([^$]+)\$\$", match =>
            {
                var token = match.Groups[1].Value;
                return properties.TryGetValue(token, out var replacement) &&
                       !string.IsNullOrEmpty(replacement) &&
                       !replacement.Contains("$$", StringComparison.Ordinal)
                    ? replacement
                    : match.Value;
            });
        }

        private static void MergeTemplateJsonOverrides(
            string? templateOverridesJson,
            string resolvedTier,
            Dictionary<string, string?> merged)
        {
            if (string.IsNullOrWhiteSpace(templateOverridesJson))
            {
                return;
            }

            try
            {
                using var doc = JsonDocument.Parse(templateOverridesJson);
                ValidateOverridesRoot(doc.RootElement);
                ApplyTemplateJsonRoot(doc.RootElement, resolvedTier, merged);
            }
            catch (JsonException ex)
            {
                throw new ArgumentException("Invalid TierParameterOverridesJson format.", ex);
            }
        }

        private static void ApplyTemplateJsonRoot(
            JsonElement root,
            string resolvedTier,
            Dictionary<string, string?> merged)
        {
            JsonElement? matchedTierObject = null;
            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Object)
                {
                    if (string.Equals(prop.Name, resolvedTier, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedTierObject = prop.Value;
                    }
                }
                else
                {
                    merged[prop.Name] = ReadPrimitiveJsonValue(prop.Value);
                }
            }

            if (matchedTierObject is not { } tierObj)
            {
                return;
            }

            foreach (var nested in tierObj.EnumerateObject())
            {
                RemoveShadowedQualifiedKeys(merged, nested.Name);
            }

            foreach (var nested in tierObj.EnumerateObject())
            {
                merged[nested.Name] = ReadPrimitiveJsonValue(nested.Value);
            }
        }

        private static void MergeRequestOverrides(
            IDictionary<string, string>? requestOverrides,
            Dictionary<string, string?> merged)
        {
            if (requestOverrides is null)
            {
                return;
            }

            foreach (var kvp in requestOverrides)
            {
                if (kvp.Value is null)
                {
                    throw new ArgumentException($"Parameter override '{kvp.Key}' must not be null.");
                }

                RemoveShadowedQualifiedKeys(merged, kvp.Key);
            }

            foreach (var kvp in requestOverrides)
            {
                merged[kvp.Key] = kvp.Value;
            }
        }

        private static void RemoveShadowedQualifiedKeys(Dictionary<string, string?> target, string overrideKey)
        {
            if (overrideKey.Contains(':'))
            {
                return;
            }

            var suffix = ":" + overrideKey;
            var toRemove = target.Keys
                .Where(k => k.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                .ToList();
            foreach (var key in toRemove)
            {
                target.Remove(key);
            }
        }
    }
}
