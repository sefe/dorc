using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;
using Dorc.Core.Interfaces;
using Dorc.PersistentData;
using Dorc.PersistentData.Sources.Interfaces;

namespace Dorc.Core.VariableResolution
{
    public class PropertyResolutionTracer : IPropertyResolutionTracer
    {
        public const int MaxRequestedProperties = 250;
        public const int MaxRequestOverrides = 100;
        public const int MaxOverrideValueLength = 16_384;

        private const int MaxRecursionDepth = 32;
        private const int MaxTotalEvaluations = 1024;
        private const int MaxChainHops = 64;
        private const int MaxExpandedValueLength = 65_536;
        private const int MaxTotalOutputChars = 512_000;
        private const string ExpressionMarker = "fn:";
        private static readonly TimeSpan SnapshotCacheTtl = TimeSpan.FromSeconds(30);

        private const int MaxDistinctExpressionCompilations = 32;

        private static readonly HashSet<string> RuntimeOnlyProperties = new(StringComparer.OrdinalIgnoreCase)
        {
            PropertyValueScopeOptionsFixed.DropFolder,
            PropertyValueScopeOptionsFixed.ScriptRoot,
            PropertyValueScopeOptionsFixed.DeploymentLogDir,
            PropertyValueScopeOptionsFixed.BuildNumber,
            PropertyValueScopeOptionsFixed.RefDataApiUrl
        };

        private readonly IPropertyValuesPersistentSource _propertyValuesPersistentSource;
        private readonly IVariableScopeOptionsResolver _variableScopeOptionsResolver;
        private readonly IConfigValuesPersistentSource? _configValuesPersistentSource;
        private readonly ISecurityPrivilegesChecker? _securityPrivilegesChecker;
        private readonly IPropertyEncryptor? _propertyEncryptor;
        private readonly IRolePrivilegesChecker? _rolePrivilegesChecker;
        private readonly IPreviewSnapshotCache? _snapshotCache;
        private readonly PropertyParser _parser = new();
        private readonly SafeExpressionPreviewEvaluator _expressionPreviewEvaluator = new();

        public PropertyResolutionTracer(
            IPropertyValuesPersistentSource propertyValuesPersistentSource,
            IVariableScopeOptionsResolver variableScopeOptionsResolver,
            IConfigValuesPersistentSource? configValuesPersistentSource,
            ISecurityPrivilegesChecker? securityPrivilegesChecker,
            IPropertyEncryptor? propertyEncryptor,
            IRolePrivilegesChecker? rolePrivilegesChecker = null,
            IPreviewSnapshotCache? snapshotCache = null)
        {
            _propertyValuesPersistentSource = propertyValuesPersistentSource;
            _variableScopeOptionsResolver = variableScopeOptionsResolver;
            _configValuesPersistentSource = configValuesPersistentSource;
            _securityPrivilegesChecker = securityPrivilegesChecker;
            _propertyEncryptor = propertyEncryptor;
            _rolePrivilegesChecker = rolePrivilegesChecker;
            _snapshotCache = snapshotCache;
        }

        public PropertyResolutionTracer(
            IPropertyValuesPersistentSource propertyValuesPersistentSource,
            IVariableScopeOptionsResolver variableScopeOptionsResolver)
            : this(propertyValuesPersistentSource, variableScopeOptionsResolver, null, null, null)
        {
        }

        public IReadOnlyList<PropertyResolutionTraceApiModel> TraceProperties(
            PropertyResolutionPreviewRequestApiModel request,
            EnvironmentApiModel? environment,
            ClaimsPrincipal user,
            CancellationToken cancellationToken = default)
        {
            if (request == null || request.PropertyNames == null || request.PropertyNames.Count == 0)
            {
                return Array.Empty<PropertyResolutionTraceApiModel>();
            }

            cancellationToken.ThrowIfCancellationRequested();

            var uniqueNames = request.PropertyNames
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(MaxRequestedProperties)
                .ToList();

            var snapshot = BuildResolutionSnapshot(request, environment, user, cancellationToken);
            var evaluatedCache = new Dictionary<string, (EvaluatedResult Result, IReadOnlyList<string> Chain)>(StringComparer.OrdinalIgnoreCase);
            var results = new List<PropertyResolutionTraceApiModel>(uniqueNames.Count);
            var remainingEvaluations = MaxTotalEvaluations;
            var remainingOutputChars = MaxTotalOutputChars;

            foreach (var propName in uniqueNames)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var activeStack = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var chain = new List<string>();
                var evaluated = EvaluateProperty(propName, snapshot, activeStack, evaluatedCache, chain, 0, ref remainingEvaluations, cancellationToken);
                var trace = ToTraceApiModel(propName, evaluated, chain, snapshot.ScopeResolutionError, ref remainingOutputChars);
                results.Add(trace);
            }

            return results;
        }

        private ResolutionSnapshot BuildResolutionSnapshot(
            PropertyResolutionPreviewRequestApiModel request,
            EnvironmentApiModel? environment,
            ClaimsPrincipal user,
            CancellationToken cancellationToken)
        {
            var baseSnapshot = GetOrBuildBaseSnapshot(environment, user, cancellationToken);
            var entries = new Dictionary<string, CandidateEntry>(baseSnapshot.Entries, StringComparer.OrdinalIgnoreCase);

            // Overlay request-enriched owner emails outside the shared base snapshot so a transient
            // directory lookup failure never poisons the cached snapshot for subsequent requests.
            if (environment?.Details?.EnvironmentOwnerEmails is { Count: > 0 } ownerEmails)
            {
                var joined = string.Join(";", ownerEmails);
                ApplyBuiltInEntry(
                    entries,
                    PropertyValueScopeOptionsFixed.EnvOwnerEmails,
                    joined,
                    PropertyResolutionValueType.String,
                    environment.EnvironmentName);
            }

            var requestSuppliedTracker = new RequestSuppliedPropertyTracker();

            if (request.RequestOverrides != null)
            {
                foreach (var ov in request.RequestOverrides)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (ov == null || string.IsNullOrWhiteSpace(ov.PropertyName))
                    {
                        continue;
                    }

                    var name = ov.PropertyName.Trim();
                    requestSuppliedTracker.Mark(name);
                    var existingEntry = entries.TryGetValue(name, out var prev) ? prev : null;
                    var isSecure = ov.IsSensitive || (existingEntry?.IsSecure ?? false);
                    var isArray = existingEntry?.IsArray ?? false;
                    var raw = isSecure ? RequestPropertyRedaction.Marker : (ov.PropertyValue ?? string.Empty);

                    entries[name] = new CandidateEntry(
                        raw,
                        raw,
                        isArray ? PropertyResolutionValueType.StringArray : PropertyResolutionValueType.String,
                        PropertyResolutionSource.RequestOverride,
                        "RequestOverride",
                        isSecure,
                        isSecure,
                        false,
                        isArray);
                }
            }

            return new ResolutionSnapshot(
                entries,
                requestSuppliedTracker,
                baseSnapshot.ScopeResolutionError,
                cancellationToken);
        }

        private BaseResolutionSnapshot GetOrBuildBaseSnapshot(
            EnvironmentApiModel? environment,
            ClaimsPrincipal user,
            CancellationToken cancellationToken)
        {
            var envName = environment?.EnvironmentName;
            var canReadConfigValues = _rolePrivilegesChecker?.IsAdmin(user) ?? false;
            string? cacheKey;
            if (!string.IsNullOrEmpty(envName))
            {
                cacheKey = $"env:{envName.Trim().ToLowerInvariant()}|admin:{canReadConfigValues}";
            }
            else
            {
                var principalKey = PreviewSnapshotCache.BuildGlobalPrincipalCacheKey(user, canReadConfigValues);
                cacheKey = principalKey != null
                    ? $"global:{principalKey}"
                    : null;
            }

            if (cacheKey != null &&
                _snapshotCache != null &&
                _snapshotCache.TryGet<BaseResolutionSnapshot>(cacheKey, out var cached) &&
                cached != null)
            {
                return cached;
            }

            var cacheVersion = _snapshotCache?.Version ?? 0;
            var built = BuildBaseSnapshotUncached(environment, user, canReadConfigValues, cancellationToken);
            if (cacheKey != null)
            {
                _snapshotCache?.SetIfVersion(cacheKey, built, SnapshotCacheTtl, cacheVersion);
            }

            return built;
        }

        private BaseResolutionSnapshot BuildBaseSnapshotUncached(
            EnvironmentApiModel? environment,
            ClaimsPrincipal user,
            bool canReadConfigValues,
            CancellationToken cancellationToken)
        {
            var entries = new Dictionary<string, CandidateEntry>(StringComparer.OrdinalIgnoreCase);
            string? scopeResolutionError = null;
            var envName = environment?.EnvironmentName;
            var envSecure = environment?.EnvironmentSecure ?? false;

            // Preview always redacts secure values and never decrypts ciphertext.
            if (!envSecure)
            {
                var globalProps = _propertyValuesPersistentSource.GetGlobalProperties();
                foreach (var prop in globalProps)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var name = prop.Property.Name;
                    var isSecure = prop.Property.Secure;
                    var isArray = prop.Property.IsArray;
                    var rawVal = isSecure ? RequestPropertyRedaction.Marker : prop.Value;

                    entries[name] = new CandidateEntry(
                        rawVal,
                        rawVal,
                        isArray ? PropertyResolutionValueType.StringArray : PropertyResolutionValueType.String,
                        PropertyResolutionSource.GlobalDefault,
                        "Default",
                        isSecure,
                        isSecure,
                        !string.IsNullOrEmpty(envName),
                        isArray);
                }
            }

            if (!string.IsNullOrEmpty(envName))
            {
                var envProps = _propertyValuesPersistentSource.GetEnvironmentProperties(envName, null);
                foreach (var prop in envProps)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var name = prop.Property.Name;
                    var filterScope = prop.PropertyValueFilter;
                    var isAncestor = !string.IsNullOrEmpty(filterScope) &&
                                     !string.Equals(filterScope, envName, StringComparison.OrdinalIgnoreCase);
                    var isSecure = prop.Property.Secure;
                    var isArray = prop.Property.IsArray;
                    var resolvedScope = string.IsNullOrEmpty(filterScope) ? envName : filterScope;
                    var rawVal = isSecure ? RequestPropertyRedaction.Marker : prop.Value;

                    entries[name] = new CandidateEntry(
                        rawVal,
                        rawVal,
                        isArray ? PropertyResolutionValueType.StringArray : PropertyResolutionValueType.String,
                        isAncestor ? PropertyResolutionSource.AncestorEnvironmentScope : PropertyResolutionSource.EnvironmentScope,
                        resolvedScope,
                        isSecure,
                        isSecure,
                        false,
                        isArray);
                }

                // Runtime parity: ConfigValue takes precedence over DB properties, and first matching
                // config key wins when both a general (IsForProd == null) and prod-specific row exist
                // (matching PendingRequestProcessor.SetUpConfigValuesAsProperties).
                if (_configValuesPersistentSource != null)
                {
                    var envIsProd = environment!.EnvironmentIsProd;
                    var seenConfigKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var configValue in _configValuesPersistentSource
                                 .GetAllConfigValues(false)
                                 .Where(cv => !cv.IsForProd.HasValue || cv.IsForProd.Value == envIsProd))
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        if (!seenConfigKeys.Add(configValue.Key))
                        {
                            continue;
                        }

                        var hasExisting = entries.TryGetValue(configValue.Key, out var existingEntry);
                        var isArray = hasExisting && existingEntry!.IsArray;
                        var isSecure = configValue.Secure || (hasExisting && existingEntry!.IsSecure);
                        var isRedacted = isSecure || !canReadConfigValues;
                        var rawVal = isRedacted ? RequestPropertyRedaction.Marker : configValue.Value;
                        entries[configValue.Key] = new CandidateEntry(
                            rawVal,
                            rawVal,
                            isArray ? PropertyResolutionValueType.StringArray : PropertyResolutionValueType.String,
                            PropertyResolutionSource.ConfigValue,
                            envName,
                            isSecure || isRedacted,
                            isRedacted,
                            false,
                            isArray);
                    }
                }

                ApplyBuiltInEntry(
                    entries,
                    PropertyValueScopeOptionsFixed.EnvironmentName,
                    envName,
                    PropertyResolutionValueType.String,
                    envName);

                var scopeCollector = new ScopeOptionsCollector();
                try
                {
                    _variableScopeOptionsResolver.SetPropertyValues(scopeCollector, environment);
                }
                catch (InvalidOperationException ex)
                {
                    scopeResolutionError = ex.Message;
                }

                foreach (var kvp in scopeCollector.Collected)
                {
                    var valObj = kvp.Value.Value;
                    var valType = GetFriendlyValueType(kvp.Value.Type);
                    if (string.Equals(kvp.Key, PropertyValueScopeOptionsFixed.EnvOwnerEmails, StringComparison.OrdinalIgnoreCase) &&
                        valObj is string[] ownerEmailArray)
                    {
                        valObj = string.Join(";", ownerEmailArray);
                        valType = PropertyResolutionValueType.String;
                    }

                    ApplyBuiltInEntry(entries, kvp.Key, valObj, valType, envName);
                }
            }
            else if (user != null)
            {
                var descriptors = _variableScopeOptionsResolver is VariableScopeOptionsResolver concreteScopeResolver
                    ? concreteScopeResolver.GetGlobalScopeOptionDescriptors(user, cancellationToken)
                    : _variableScopeOptionsResolver.GetGlobalScopeOptionDescriptors(user);
                foreach (var descriptor in descriptors)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var tokenName = descriptor.TokenName;
                    if (string.IsNullOrWhiteSpace(tokenName) ||
                        entries.ContainsKey(tokenName) ||
                        RuntimeOnlyProperties.Contains(tokenName))
                    {
                        continue;
                    }

                    var sampleText = descriptor.SampleValue switch
                    {
                        string[] arr => string.Join(", ", arr),
                        IEnumerable<string> seq => string.Join(", ", seq),
                        null => null,
                        _ => descriptor.SampleValue!.ToString()
                    };
                    entries[tokenName] = new CandidateEntry(
                        sampleText,
                        descriptor.SampleValue,
                        PropertyResolutionValueType.String,
                        PropertyResolutionSource.BuiltInScopeOption,
                        "Default",
                        false,
                        false,
                        false,
                        false,
                        IsGlobalPlaceholder: descriptor.Kind is ScopeOptionDescriptorKind.BuiltIn
                            or ScopeOptionDescriptorKind.Placeholder
                            or ScopeOptionDescriptorKind.ComponentTag
                            or ScopeOptionDescriptorKind.RuntimeOnly,
                        CollisionDiagnostic: descriptor.HasCollision ? descriptor.CollisionDiagnostic : null);
                }
            }

            return new BaseResolutionSnapshot(entries, scopeResolutionError);
        }

        private static void ApplyBuiltInEntry(
            Dictionary<string, CandidateEntry> entries,
            string key,
            object? valObj,
            PropertyResolutionValueType valType,
            string? envName)
        {
            var hasExisting = entries.TryGetValue(key, out var existingEntry);
            var existingIsArray = hasExisting && existingEntry!.IsArray;
            var existingIsSecure = hasExisting && existingEntry!.IsSecure;
            var existingIsRedacted = hasExisting && existingEntry!.IsRedactedSecret;

            var isArray = existingIsArray || valObj is string[];
            if (existingIsRedacted)
            {
                entries[key] = new CandidateEntry(
                    RequestPropertyRedaction.Marker,
                    RequestPropertyRedaction.Marker,
                    PropertyResolutionValueType.String,
                    PropertyResolutionSource.BuiltInScopeOption,
                    envName,
                    true,
                    true,
                    false,
                    isArray);
                return;
            }

            var strRepr = valObj is string s ? s : JsonSerializer.Serialize(valObj);
            entries[key] = new CandidateEntry(
                strRepr,
                valObj,
                isArray && valObj is string or string[] ? PropertyResolutionValueType.StringArray : valType,
                PropertyResolutionSource.BuiltInScopeOption,
                envName,
                existingIsSecure,
                false,
                false,
                isArray);
        }

        private EvaluatedResult EvaluateProperty(
            string propertyName,
            ResolutionSnapshot snapshot,
            HashSet<string> activeStack,
            Dictionary<string, (EvaluatedResult Result, IReadOnlyList<string> Chain)> evaluatedCache,
            List<string> chain,
            int depth,
            ref int remainingEvaluations,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (evaluatedCache.TryGetValue(propertyName, out var cached))
            {
                AppendChainBounded(chain, cached.Chain);
                return cached.Result;
            }

            var hasFoundEntry = snapshot.Entries.TryGetValue(propertyName, out var foundEntry);
            var isSeededAtRuntimeWithoutOverride =
                RuntimeOnlyProperties.Contains(propertyName) &&
                (!hasFoundEntry || foundEntry!.Source is not (PropertyResolutionSource.BuiltInScopeOption or PropertyResolutionSource.RequestOverride));

            if (!hasFoundEntry || isSeededAtRuntimeWithoutOverride)
            {
                if (RuntimeOnlyProperties.Contains(propertyName))
                {
                    var runtimeHop = $"${propertyName}$ -> [RuntimeOnly]";
                    chain.Add(runtimeHop);
                    var runtimeRes = new EvaluatedResult(
                        PropertyResolutionSource.RuntimeOnly,
                        "MonitorRuntime",
                        null,
                        null,
                        PropertyResolutionValueType.String,
                        false,
                        false,
                        PropertyResolutionDiagnostic.RuntimeOnly,
                        null);
                    evaluatedCache[propertyName] = (runtimeRes, new[] { runtimeHop });
                    return runtimeRes;
                }

                var missingHop = $"${propertyName}$ -> [Unresolved]";
                chain.Add(missingHop);
                var missingRes = new EvaluatedResult(
                    PropertyResolutionSource.Unresolved,
                    null,
                    null,
                    null,
                    PropertyResolutionValueType.String,
                    false,
                    false,
                    PropertyResolutionDiagnostic.MissingInScope,
                    null);
                evaluatedCache[propertyName] = (missingRes, new[] { missingHop });
                return missingRes;
            }

            var entry = foundEntry!;

            if (remainingEvaluations <= 0)
            {
                chain.Add($"${propertyName}$ -> [BudgetExhausted]");
                return new EvaluatedResult(
                    entry.Source,
                    entry.ScopeName,
                    entry.RawValue,
                    null,
                    entry.ValueType,
                    entry.IsSecure,
                    entry.IsRedactedSecret,
                    PropertyResolutionDiagnostic.BudgetExhausted,
                    null);
            }

            if (depth > MaxRecursionDepth)
            {
                chain.Add($"${propertyName}$ -> [DepthLimitExceeded]");
                return new EvaluatedResult(
                    entry.Source,
                    entry.ScopeName,
                    entry.RawValue,
                    null,
                    entry.ValueType,
                    entry.IsSecure,
                    entry.IsRedactedSecret,
                    PropertyResolutionDiagnostic.DepthLimitExceeded,
                    null);
            }

            if (!activeStack.Add(propertyName))
            {
                chain.Add($"${propertyName}$ -> [CircularReference]");
                return new EvaluatedResult(
                    entry.Source,
                    entry.ScopeName,
                    entry.RawValue,
                    null,
                    entry.ValueType,
                    entry.IsSecure,
                    entry.IsRedactedSecret,
                    PropertyResolutionDiagnostic.CircularReference,
                    null);
            }

            remainingEvaluations--;

            var localChain = new List<string>();
            try
            {
                if (entry.IsRedactedSecret)
                {
                    localChain.Add($"${propertyName}$ ({entry.Source}) -> {RequestPropertyRedaction.Marker}");
                    var redactedRes = new EvaluatedResult(
                        entry.Source,
                        entry.ScopeName,
                        RequestPropertyRedaction.Marker,
                        JsonSerializer.Serialize(RequestPropertyRedaction.Marker),
                        entry.ValueType,
                        true,
                        true,
                        PropertyResolutionDiagnostic.Redacted,
                        RequestPropertyRedaction.Marker);
                    evaluatedCache[propertyName] = (redactedRes, localChain);
                    AppendChainBounded(chain, localChain);
                    return redactedRes;
                }

                if (entry.CollisionDiagnostic != null)
                {
                    localChain.Add($"${propertyName}$ ({entry.Source}) -> [ScopeResolutionError: {entry.CollisionDiagnostic}]");
                    var collisionRes = new EvaluatedResult(
                        entry.Source,
                        entry.ScopeName,
                        entry.RawValue,
                        null,
                        entry.ValueType,
                        false,
                        false,
                        PropertyResolutionDiagnostic.ScopeResolutionError,
                        null,
                        IsPlaceholder: entry.IsGlobalPlaceholder,
                        ItemScopeError: entry.CollisionDiagnostic);
                    evaluatedCache[propertyName] = (collisionRes, localChain);
                    AppendChainBounded(chain, localChain);
                    return collisionRes;
                }

                if (entry.IsGlobalPlaceholder)
                {
                    localChain.Add($"${propertyName}$ ({entry.Source}) -> [Placeholder]");
                    var placeholderRes = new EvaluatedResult(
                        entry.Source,
                        entry.ScopeName,
                        entry.RawValue,
                        entry.RawValue != null ? JsonSerializer.Serialize(entry.RawValue) : null,
                        entry.ValueType,
                        false,
                        false,
                        PropertyResolutionDiagnostic.RuntimeOnly,
                        entry.RawValue,
                        IsPlaceholder: true);
                    evaluatedCache[propertyName] = (placeholderRes, localChain);
                    AppendChainBounded(chain, localChain);
                    return placeholderRes;
                }

                if (entry.IsSecure || entry.TypedValue is not string rawString)
                {
                    var serialized = JsonSerializer.Serialize(entry.TypedValue);
                    localChain.Add($"${propertyName}$ ({entry.Source}) -> {entry.ValueType}");
                    var typedRes = new EvaluatedResult(
                        entry.Source,
                        entry.ScopeName,
                        entry.RawValue,
                        serialized,
                        entry.ValueType,
                        entry.IsSecure,
                        false,
                        entry.IsFromFallbackDefault
                            ? PropertyResolutionDiagnostic.FallbackToDefault
                            : PropertyResolutionDiagnostic.Ok,
                        entry.TypedValue);
                    evaluatedCache[propertyName] = (typedRes, localChain);
                    AppendChainBounded(chain, localChain);
                    return typedRes;
                }

                // Runtime parity: IsArray properties are parsed as JSON string[] and evaluated element-wise.
                if (entry.IsArray)
                {
                    var arrayRes = EvaluateArrayProperty(
                        propertyName,
                        rawString,
                        entry,
                        snapshot,
                        activeStack,
                        evaluatedCache,
                        localChain,
                        depth,
                        ref remainingEvaluations,
                        cancellationToken);
                    if (arrayRes.Diagnostic is not (PropertyResolutionDiagnostic.CircularReference
                        or PropertyResolutionDiagnostic.DepthLimitExceeded
                        or PropertyResolutionDiagnostic.BudgetExhausted))
                    {
                        evaluatedCache[propertyName] = (arrayRes, localChain);
                    }

                    AppendChainBounded(chain, localChain);
                    return arrayRes;
                }

                var scalarRes = EvaluateScalarString(
                    propertyName,
                    rawString,
                    entry,
                    snapshot,
                    activeStack,
                    evaluatedCache,
                    localChain,
                    depth,
                    ref remainingEvaluations,
                    cancellationToken);

                if (scalarRes.Diagnostic is not (PropertyResolutionDiagnostic.CircularReference
                    or PropertyResolutionDiagnostic.DepthLimitExceeded
                    or PropertyResolutionDiagnostic.BudgetExhausted))
                {
                    evaluatedCache[propertyName] = (scalarRes, localChain);
                }

                AppendChainBounded(chain, localChain);
                return scalarRes;
            }
            finally
            {
                activeStack.Remove(propertyName);
            }
        }

        private EvaluatedResult EvaluateArrayProperty(
            string propertyName,
            string rawString,
            CandidateEntry entry,
            ResolutionSnapshot snapshot,
            HashSet<string> activeStack,
            Dictionary<string, (EvaluatedResult Result, IReadOnlyList<string> Chain)> evaluatedCache,
            List<string> localChain,
            int depth,
            ref int remainingEvaluations,
            CancellationToken cancellationToken)
        {
            if (TryParseJsonStringArray(rawString, out var parsedElements))
            {
                const int maxExpandedElements = 2000;
                if (parsedElements.Length > maxExpandedElements)
                {
                    return new EvaluatedResult(
                        entry.Source,
                        entry.ScopeName,
                        rawString,
                        null,
                        PropertyResolutionValueType.StringArray,
                        entry.IsSecure,
                        false,
                        PropertyResolutionDiagnostic.BudgetExhausted,
                        null);
                }

                var resolvedElements = new List<string>(parsedElements.Length);
                var accumulatedChars = 0;
                var anySecure = entry.IsSecure;
                var diagnostic = entry.IsFromFallbackDefault
                    ? PropertyResolutionDiagnostic.FallbackToDefault
                    : PropertyResolutionDiagnostic.Ok;

                foreach (var element in parsedElements)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (remainingEvaluations <= 0)
                    {
                        return new EvaluatedResult(
                            entry.Source,
                            entry.ScopeName,
                            rawString,
                            null,
                            PropertyResolutionValueType.StringArray,
                            anySecure,
                            false,
                            PropertyResolutionDiagnostic.BudgetExhausted,
                            null);
                    }

                    remainingEvaluations--;

                    var elemRes = EvaluateScalarString(
                        propertyName,
                        element ?? string.Empty,
                        entry,
                        snapshot,
                        activeStack,
                        evaluatedCache,
                        localChain,
                        depth,
                        ref remainingEvaluations,
                        cancellationToken);

                    if (elemRes.IsRedactedSecret)
                    {
                        return new EvaluatedResult(
                            entry.Source,
                            entry.ScopeName,
                            RequestPropertyRedaction.Marker,
                            JsonSerializer.Serialize(RequestPropertyRedaction.Marker),
                            PropertyResolutionValueType.StringArray,
                            true,
                            true,
                            PropertyResolutionDiagnostic.Redacted,
                            RequestPropertyRedaction.Marker);
                    }

                    if (elemRes.Diagnostic is PropertyResolutionDiagnostic.CircularReference
                        or PropertyResolutionDiagnostic.DepthLimitExceeded
                        or PropertyResolutionDiagnostic.BudgetExhausted)
                    {
                        return new EvaluatedResult(
                            entry.Source,
                            entry.ScopeName,
                            rawString,
                            null,
                            PropertyResolutionValueType.StringArray,
                            anySecure || elemRes.IsSecure,
                            false,
                            elemRes.Diagnostic,
                            null);
                    }

                    if (elemRes.IsSecure)
                    {
                        anySecure = true;
                    }

                    if (elemRes.Diagnostic is not (PropertyResolutionDiagnostic.Ok or PropertyResolutionDiagnostic.FallbackToDefault) &&
                        diagnostic is PropertyResolutionDiagnostic.Ok or PropertyResolutionDiagnostic.FallbackToDefault)
                    {
                        diagnostic = elemRes.Diagnostic;
                    }

                    if (elemRes.RawResolvedObject is string[] nestedStrings)
                    {
                        foreach (var val in nestedStrings.Select(nested => nested ?? string.Empty))
                        {
                            accumulatedChars += val.Length;
                            if (resolvedElements.Count >= maxExpandedElements || accumulatedChars > MaxTotalOutputChars)
                            {
                                return new EvaluatedResult(
                                    entry.Source,
                                    entry.ScopeName,
                                    rawString,
                                    null,
                                    PropertyResolutionValueType.StringArray,
                                    anySecure,
                                    false,
                                    PropertyResolutionDiagnostic.BudgetExhausted,
                                    null);
                            }

                            resolvedElements.Add(val);
                        }
                    }
                    else if (elemRes.RawResolvedObject == null)
                    {
                        return new EvaluatedResult(
                            entry.Source,
                            entry.ScopeName,
                            rawString,
                            JsonSerializer.Serialize(rawString),
                            PropertyResolutionValueType.StringArray,
                            anySecure,
                            false,
                            elemRes.Diagnostic,
                            null);
                    }
                    else
                    {
                        var val = Convert.ToString(elemRes.RawResolvedObject) ?? string.Empty;
                        accumulatedChars += val.Length;
                        if (resolvedElements.Count >= maxExpandedElements || accumulatedChars > MaxTotalOutputChars)
                        {
                            return new EvaluatedResult(
                                entry.Source,
                                entry.ScopeName,
                                rawString,
                                null,
                                PropertyResolutionValueType.StringArray,
                                anySecure,
                                false,
                                PropertyResolutionDiagnostic.BudgetExhausted,
                                null);
                        }

                        resolvedElements.Add(val);
                    }
                }

                var finalArray = resolvedElements.ToArray();
                return new EvaluatedResult(
                    entry.Source,
                    entry.ScopeName,
                    rawString,
                    JsonSerializer.Serialize(finalArray),
                    PropertyResolutionValueType.StringArray,
                    anySecure,
                    false,
                    diagnostic,
                    finalArray);
            }

            // Non-JSON-array value on an IsArray property: resolve as scalar and wrap if not already string[]
            var singleRes = EvaluateScalarString(
                propertyName,
                rawString,
                entry,
                snapshot,
                activeStack,
                evaluatedCache,
                localChain,
                depth,
                ref remainingEvaluations,
                cancellationToken);

            if (singleRes.IsRedactedSecret || singleRes.RawResolvedObject == null)
            {
                return singleRes;
            }

            if (singleRes.RawResolvedObject is string[] resolvedArr)
            {
                return singleRes with
                {
                    ValueType = PropertyResolutionValueType.StringArray,
                    ResolvedValueJson = JsonSerializer.Serialize(resolvedArr)
                };
            }

            var wrapped = new[] { Convert.ToString(singleRes.RawResolvedObject) ?? string.Empty };
            return singleRes with
            {
                ValueType = PropertyResolutionValueType.StringArray,
                ResolvedValueJson = JsonSerializer.Serialize(wrapped),
                RawResolvedObject = wrapped
            };
        }

        private EvaluatedResult EvaluateScalarString(
            string propertyName,
            string rawString,
            CandidateEntry entry,
            ResolutionSnapshot snapshot,
            HashSet<string> activeStack,
            Dictionary<string, (EvaluatedResult Result, IReadOnlyList<string> Chain)> evaluatedCache,
            List<string> localChain,
            int depth,
            ref int remainingEvaluations,
            CancellationToken cancellationToken)
        {
            List<Token> tokens;
            try
            {
                tokens = _parser.Parse(rawString).ToList();
            }
            catch (InvalidOperationException)
            {
                // Runtime parity: if an fn: expression contains '$' (for example C# string
                // interpolation fn:$"api-{1+1}") that fails DORC token parsing, runtime keeps the
                // original string and passes it to expression evaluation when not request-influenced.
                if (rawString.StartsWith("fn:", StringComparison.OrdinalIgnoreCase))
                {
                    return EvaluateCandidateValue(
                        propertyName,
                        rawString,
                        rawString,
                        entry.ValueType,
                        entry.IsSecure,
                        entry,
                        snapshot,
                        localChain);
                }

                localChain.Add($"${propertyName}$ ({entry.Source}) -> [UnclosedToken]");
                return new EvaluatedResult(
                    entry.Source,
                    entry.ScopeName,
                    rawString,
                    JsonSerializer.Serialize(rawString),
                    entry.ValueType,
                    entry.IsSecure,
                    false,
                    PropertyResolutionDiagnostic.UnclosedToken,
                    rawString);
            }

            if (!tokens.Any(t => t is PropertyToken))
            {
                var unescaped = string.Concat(tokens.Select(t => t.Value));
                return EvaluateCandidateValue(
                    propertyName,
                    rawString,
                    unescaped,
                    entry.ValueType,
                    entry.IsSecure,
                    entry,
                    snapshot,
                    localChain);
            }

            var evaluatedParts = new List<(Token Token, EvaluatedResult? ChildResult)>(tokens.Count);
            var anyChildRedactedSecret = false;
            var anyChildSecure = entry.IsSecure;
            PropertyResolutionDiagnostic? childStoppingDiagnostic = null;
            var anyChildMissing = false;
            var anyNonStringInConcat = false;
            PropertyResolutionDiagnostic? childSpecialDiagnostic = null;

            foreach (var token in tokens)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (token is PropertyToken propToken)
                {
                    var childResult = EvaluateProperty(
                        propToken.Value,
                        snapshot,
                        activeStack,
                        evaluatedCache,
                        localChain,
                        depth + 1,
                        ref remainingEvaluations,
                        cancellationToken);

                    evaluatedParts.Add((token, childResult));

                    if (childResult.IsRedactedSecret)
                    {
                        anyChildRedactedSecret = true;
                    }

                    if (childResult.IsSecure)
                    {
                        anyChildSecure = true;
                    }

                    if (childResult.Diagnostic is PropertyResolutionDiagnostic.CircularReference
                        or PropertyResolutionDiagnostic.DepthLimitExceeded
                        or PropertyResolutionDiagnostic.BudgetExhausted)
                    {
                        childStoppingDiagnostic ??= childResult.Diagnostic;
                    }
                    else if (childResult.RawResolvedObject == null)
                    {
                        anyChildMissing = true;
                        childSpecialDiagnostic ??= childResult.Diagnostic;
                    }
                    else if (childResult.Diagnostic is not (PropertyResolutionDiagnostic.Ok or PropertyResolutionDiagnostic.FallbackToDefault))
                    {
                        childSpecialDiagnostic ??= childResult.Diagnostic;
                    }

                    if (tokens.Count > 1 &&
                        childResult.RawResolvedObject is not (string or string[] or ValueType))
                    {
                        anyNonStringInConcat = true;
                    }
                }
                else
                {
                    evaluatedParts.Add((token, null));
                }
            }

            if (anyChildRedactedSecret)
            {
                localChain.Add($"${propertyName}$ ({entry.Source}) -> {RequestPropertyRedaction.Marker} (transitive secret)");
                return new EvaluatedResult(
                    entry.Source,
                    entry.ScopeName,
                    RequestPropertyRedaction.Marker,
                    JsonSerializer.Serialize(RequestPropertyRedaction.Marker),
                    PropertyResolutionValueType.String,
                    true,
                    true,
                    PropertyResolutionDiagnostic.Redacted,
                    RequestPropertyRedaction.Marker);
            }

            if (childStoppingDiagnostic != null)
            {
                return new EvaluatedResult(
                    entry.Source,
                    entry.ScopeName,
                    rawString,
                    null,
                    PropertyResolutionValueType.String,
                    anyChildSecure,
                    false,
                    childStoppingDiagnostic.Value,
                    null);
            }

            if (anyChildMissing)
            {
                if (rawString.StartsWith(ExpressionMarker, StringComparison.Ordinal))
                {
                    // Runtime preserves the original string on a missing/failed dependency and still passes it to fn: evaluation.
                    var missingEval = EvaluateCandidateValue(
                        propertyName,
                        rawString,
                        rawString,
                        PropertyResolutionValueType.String,
                        anyChildSecure,
                        entry,
                        snapshot,
                        localChain);
                    if (missingEval.Diagnostic is PropertyResolutionDiagnostic.Ok or PropertyResolutionDiagnostic.FallbackToDefault)
                    {
                        return missingEval with
                        {
                            Diagnostic = childSpecialDiagnostic ?? PropertyResolutionDiagnostic.MissingInScope
                        };
                    }

                    if (missingEval.Diagnostic == PropertyResolutionDiagnostic.ExpressionCompileError)
                    {
                        return missingEval with
                        {
                            Diagnostic = childSpecialDiagnostic ?? PropertyResolutionDiagnostic.MissingInScope,
                            RawResolvedObject = null
                        };
                    }
                }

                localChain.Add($"${propertyName}$ ({entry.Source}) -> {FormatPreviewSnippet(rawString)} (unresolved dependency)");
                return new EvaluatedResult(
                    entry.Source,
                    entry.ScopeName,
                    rawString,
                    JsonSerializer.Serialize(rawString),
                    PropertyResolutionValueType.String,
                    anyChildSecure,
                    false,
                    childSpecialDiagnostic ?? PropertyResolutionDiagnostic.MissingInScope,
                    rawString);
            }

            if (evaluatedParts.Count == 1)
            {
                var singleChild = evaluatedParts[0].ChildResult!;
                if (singleChild.RawResolvedObject is string singleValStr &&
                    singleChild.Diagnostic is PropertyResolutionDiagnostic.Ok or PropertyResolutionDiagnostic.FallbackToDefault &&
                    singleValStr.StartsWith(ExpressionMarker, StringComparison.Ordinal))
                {
                    localChain.Add($"${propertyName}$ ({entry.Source}) -> ${evaluatedParts[0].Token.Value}$");
                    return EvaluateCandidateValue(
                        propertyName,
                        rawString,
                        singleValStr,
                        singleChild.ValueType,
                        anyChildSecure,
                        entry,
                        snapshot,
                        localChain);
                }

                var diag = singleChild.Diagnostic;
                if (diag == PropertyResolutionDiagnostic.Ok && entry.IsFromFallbackDefault)
                {
                    diag = PropertyResolutionDiagnostic.FallbackToDefault;
                }

                localChain.Add($"${propertyName}$ ({entry.Source}) -> ${evaluatedParts[0].Token.Value}$");
                return new EvaluatedResult(
                    entry.Source,
                    entry.ScopeName,
                    rawString,
                    singleChild.ResolvedValueJson,
                    singleChild.ValueType,
                    anyChildSecure,
                    false,
                    diag,
                    singleChild.RawResolvedObject);
            }

            // Runtime parity: PropertyEvaluator joins string[] elements with "," when interpolating in text.
            var sb = new StringBuilder();
            var valueTruncated = false;
            foreach (var (token, child) in evaluatedParts)
            {
                var chunkText = child != null
                    ? (child.RawResolvedObject is string[] stringItems
                        ? string.Join(",", stringItems)
                        : $"{child.RawResolvedObject}")
                    : token.Value;

                var remaining = MaxExpandedValueLength - sb.Length;
                if (chunkText.Length > remaining)
                {
                    sb.Append(chunkText[..remaining]);
                    valueTruncated = true;
                }
                else
                {
                    sb.Append(chunkText);
                }
            }

            var finalStr = sb.ToString();
            if (childSpecialDiagnostic != null || anyNonStringInConcat || valueTruncated)
            {
                var finalDiag = childSpecialDiagnostic
                                ?? (anyNonStringInConcat
                                    ? PropertyResolutionDiagnostic.NonStringInConcatenation
                                    : PropertyResolutionDiagnostic.ValueTruncated);

                if (childSpecialDiagnostic != null &&
                    !anyNonStringInConcat &&
                    !valueTruncated &&
                    finalStr.StartsWith(ExpressionMarker, StringComparison.Ordinal))
                {
                    var recoveredEval = EvaluateCandidateValue(
                        propertyName,
                        rawString,
                        finalStr,
                        PropertyResolutionValueType.String,
                        anyChildSecure,
                        entry,
                        snapshot,
                        localChain);
                    if (recoveredEval.Diagnostic is PropertyResolutionDiagnostic.Ok or PropertyResolutionDiagnostic.FallbackToDefault)
                    {
                        return recoveredEval with { Diagnostic = finalDiag };
                    }

                    if (recoveredEval.Diagnostic == PropertyResolutionDiagnostic.ExpressionCompileError)
                    {
                        return recoveredEval;
                    }
                }

                var specialChainRhs = anyChildSecure
                    ? RequestPropertyRedaction.Marker
                    : FormatPreviewSnippet(finalStr);
                localChain.Add($"${propertyName}$ ({entry.Source}) -> {specialChainRhs}");
                return new EvaluatedResult(
                    entry.Source,
                    entry.ScopeName,
                    rawString,
                    JsonSerializer.Serialize(finalStr),
                    PropertyResolutionValueType.String,
                    anyChildSecure,
                    false,
                    finalDiag,
                    finalStr);
            }

            return EvaluateCandidateValue(
                propertyName,
                rawString,
                finalStr,
                PropertyResolutionValueType.String,
                anyChildSecure,
                entry,
                snapshot,
                localChain);
        }

        private static bool TryParseJsonStringArray(string value, out string[] elements)
        {
            elements = Array.Empty<string>();
            if (!value.TrimStart().StartsWith("[", StringComparison.Ordinal))
            {
                return false;
            }

            try
            {
                elements = JsonSerializer.Deserialize<string[]>(value) ?? Array.Empty<string>();
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private static void AppendChainBounded(List<string> destination, IReadOnlyList<string> source)
        {
            for (var i = 0; i < source.Count && destination.Count < MaxChainHops; i++)
            {
                destination.Add(source[i]);
            }
        }

        private EvaluatedResult EvaluateCandidateValue(
            string propertyName,
            string rawString,
            string candidateString,
            PropertyResolutionValueType defaultValueType,
            bool isSecure,
            CandidateEntry entry,
            ResolutionSnapshot snapshot,
            List<string> localChain)
        {
            var candidatePreview = isSecure
                ? RequestPropertyRedaction.Marker
                : FormatPreviewSnippet(candidateString);

            if (candidateString.StartsWith(ExpressionMarker, StringComparison.Ordinal))
            {
                var isInfluenced = snapshot.RequestSuppliedTracker.IsInfluenced(
                    propertyName,
                    name => snapshot.Entries.TryGetValue(name, out var candidate) && !candidate.IsSecure
                        ? candidate.RawValue
                        : string.Empty);

                if (isInfluenced)
                {
                    localChain.Add($"${propertyName}$ ({entry.Source}) -> {candidatePreview}");
                    return new EvaluatedResult(
                        entry.Source,
                        entry.ScopeName,
                        rawString,
                        JsonSerializer.Serialize(candidateString),
                        defaultValueType,
                        isSecure,
                        false,
                        PropertyResolutionDiagnostic.ExpressionBlockedByOverride,
                        candidateString);
                }

                ExpressionPreviewResult evalOutcome;
                if (!snapshot.ExpressionCache.TryGetValue(candidateString, out evalOutcome!))
                {
                    if (snapshot.DistinctExpressionCompilations >= MaxDistinctExpressionCompilations)
                    {
                        evalOutcome = new ExpressionPreviewResult(ExpressionPreviewStatus.Deferred, null);
                    }
                    else
                    {
                        snapshot.DistinctExpressionCompilations++;
                        evalOutcome = _expressionPreviewEvaluator.Evaluate(candidateString, snapshot.CancellationToken);
                    }

                    snapshot.ExpressionCache[candidateString] = evalOutcome;
                }
                if (evalOutcome.Status == ExpressionPreviewStatus.Evaluated && evalOutcome.Value != null)
                {
                    var evaluatedValue = evalOutcome.Value;
                    var evaluatedType = GetFriendlyValueType(evaluatedValue.GetType());
                    var evaluatedJson = JsonSerializer.Serialize(evaluatedValue);
                    var evaluatedDisplay = evaluatedValue is string evaluatedStr ? evaluatedStr : evaluatedJson;
                    var evaluatedPreview = isSecure
                        ? RequestPropertyRedaction.Marker
                        : FormatPreviewSnippet(evaluatedDisplay);
                    var evaluatedDiag = entry.IsFromFallbackDefault
                        ? PropertyResolutionDiagnostic.FallbackToDefault
                        : PropertyResolutionDiagnostic.Ok;
                    localChain.Add(
                        $"${propertyName}$ ({entry.Source}) -> {candidatePreview} => {evaluatedPreview}");
                    return new EvaluatedResult(
                        entry.Source,
                        entry.ScopeName,
                        rawString,
                        evaluatedJson,
                        evaluatedType,
                        isSecure,
                        false,
                        evaluatedDiag,
                        evaluatedValue);
                }

                var exprDiag = evalOutcome.Status == ExpressionPreviewStatus.CompileError
                    ? PropertyResolutionDiagnostic.ExpressionCompileError
                    : PropertyResolutionDiagnostic.ExpressionDeferred;

                localChain.Add($"${propertyName}$ ({entry.Source}) -> {candidatePreview}");
                return new EvaluatedResult(
                    entry.Source,
                    entry.ScopeName,
                    rawString,
                    JsonSerializer.Serialize(candidateString),
                    defaultValueType,
                    isSecure,
                    false,
                    exprDiag,
                    // At runtime a compile error returns null from GetPropertyValue so parent interpolations keep their literal token.
                    exprDiag == PropertyResolutionDiagnostic.ExpressionCompileError ? null : candidateString);
            }

            var diagnostic = entry.IsFromFallbackDefault
                ? PropertyResolutionDiagnostic.FallbackToDefault
                : PropertyResolutionDiagnostic.Ok;
            localChain.Add($"${propertyName}$ ({entry.Source}) -> {candidatePreview}");
            return new EvaluatedResult(
                entry.Source,
                entry.ScopeName,
                rawString,
                JsonSerializer.Serialize(candidateString),
                defaultValueType,
                isSecure,
                false,
                diagnostic,
                candidateString);
        }

        private static PropertyResolutionTraceApiModel ToTraceApiModel(
            string propertyName,
            EvaluatedResult evaluated,
            List<string> chain,
            string? requestScopeError,
            ref int remainingOutputChars)
        {
            var resolvedJson = evaluated.ResolvedValueJson;
            var rawValue = evaluated.RawValue;
            var diagnostic = evaluated.Diagnostic;

            var estimatedChars = (resolvedJson?.Length ?? 0) + (rawValue?.Length ?? 0);
            if (estimatedChars > remainingOutputChars)
            {
                if (resolvedJson != null && resolvedJson.Length > Math.Max(0, remainingOutputChars))
                {
                    resolvedJson = null;
                    if (diagnostic is PropertyResolutionDiagnostic.Ok or PropertyResolutionDiagnostic.FallbackToDefault)
                    {
                        diagnostic = PropertyResolutionDiagnostic.ValueTruncated;
                    }
                }

                var remainingForRaw = Math.Max(0, remainingOutputChars - (resolvedJson?.Length ?? 0));
                if (rawValue != null && rawValue.Length > remainingForRaw)
                {
                    rawValue = remainingForRaw > 3
                        ? rawValue.Substring(0, remainingForRaw - 3) + "..."
                        : null;
                    if (diagnostic is PropertyResolutionDiagnostic.Ok or PropertyResolutionDiagnostic.FallbackToDefault)
                    {
                        diagnostic = PropertyResolutionDiagnostic.ValueTruncated;
                    }
                }

                remainingOutputChars = 0;
            }
            else
            {
                remainingOutputChars -= estimatedChars;
            }

            var effectiveScopeError = evaluated.ItemScopeError ?? requestScopeError;

            return new PropertyResolutionTraceApiModel
            {
                PropertyName = propertyName,
                RawValue = rawValue,
                ResolvedValueJson = resolvedJson,
                ValueType = evaluated.ValueType,
                Source = evaluated.Source,
                ScopeName = evaluated.ScopeName,
                ResolutionChain = chain,
                IsSecure = evaluated.IsSecure,
                IsPlaceholder = evaluated.IsPlaceholder,
                Diagnostic = diagnostic,
                ScopeResolutionError = effectiveScopeError
            };
        }

        private static PropertyResolutionValueType GetFriendlyValueType(Type type)
        {
            if (type == typeof(string)) return PropertyResolutionValueType.String;
            if (type == typeof(string[])) return PropertyResolutionValueType.StringArray;
            if (type == typeof(int)) return PropertyResolutionValueType.Int32;
            if (type == typeof(long)) return PropertyResolutionValueType.Int64;
            if (type == typeof(double)) return PropertyResolutionValueType.Double;
            if (type == typeof(decimal)) return PropertyResolutionValueType.Decimal;
            if (type == typeof(bool)) return PropertyResolutionValueType.Boolean;
            if (type == typeof(char)) return PropertyResolutionValueType.Char;
            if (type.IsArray) return PropertyResolutionValueType.Array;
            return PropertyResolutionValueType.Object;
        }

        private static string FormatPreviewSnippet(string value) =>
            value.Length <= 80 ? value : value.Substring(0, 77) + "...";

        private sealed record CandidateEntry(
            string? RawValue,
            object? TypedValue,
            PropertyResolutionValueType ValueType,
            PropertyResolutionSource Source,
            string? ScopeName,
            bool IsSecure,
            bool IsRedactedSecret,
            bool IsFromFallbackDefault,
            bool IsArray,
            bool IsGlobalPlaceholder = false,
            string? CollisionDiagnostic = null);

        private sealed record EvaluatedResult(
            PropertyResolutionSource Source,
            string? ScopeName,
            string? RawValue,
            string? ResolvedValueJson,
            PropertyResolutionValueType ValueType,
            bool IsSecure,
            bool IsRedactedSecret,
            PropertyResolutionDiagnostic Diagnostic,
            object? RawResolvedObject,
            bool IsPlaceholder = false,
            string? ItemScopeError = null);

        private sealed record BaseResolutionSnapshot(
            Dictionary<string, CandidateEntry> Entries,
            string? ScopeResolutionError = null);

        private sealed class ResolutionSnapshot
        {
            public ResolutionSnapshot(
                Dictionary<string, CandidateEntry> entries,
                RequestSuppliedPropertyTracker requestSuppliedTracker,
                string? scopeResolutionError = null,
                CancellationToken cancellationToken = default)
            {
                Entries = entries;
                RequestSuppliedTracker = requestSuppliedTracker;
                ScopeResolutionError = scopeResolutionError;
                CancellationToken = cancellationToken;
            }

            public Dictionary<string, CandidateEntry> Entries { get; }
            public RequestSuppliedPropertyTracker RequestSuppliedTracker { get; }
            public string? ScopeResolutionError { get; }
            public CancellationToken CancellationToken { get; }
            public Dictionary<string, ExpressionPreviewResult> ExpressionCache { get; } = new(StringComparer.Ordinal);
            public int DistinctExpressionCompilations { get; set; }
        }

        private sealed class ScopeOptionsCollector : IVariableResolver
        {
            public Dictionary<string, VariableValue> Collected { get; } =
                new(StringComparer.OrdinalIgnoreCase);

            public bool PropertiesLoaded() => true;

            public IDictionary<string, VariableValue> LocalProperties() => Collected;

            public IDictionary<string, VariableValue> LoadProperties() => Collected;

            public VariableValue? GetPropertyValue(string property) => null;

            public void SetPropertyValue(string property, VariableValue? value)
            {
                Collected[property] = value!;
            }

            public void SetPropertyValue(string property, string value)
            {
                Collected[property] = new VariableValue { Value = value ?? string.Empty, Type = typeof(string) };
            }

            public void SetRequestSuppliedPropertyValue(string property, string value) =>
                SetPropertyValue(property, value);
        }
    }
}
