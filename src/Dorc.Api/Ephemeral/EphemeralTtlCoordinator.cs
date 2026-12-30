using System.Security.Claims;
using Dorc.ApiModel;
using Dorc.PersistentData.Sources.Interfaces;

namespace Dorc.Api.Ephemeral
{
    public interface IEphemeralTtlCoordinator
    {
        EphemeralOutcome<EnvironmentApiModel> ExtendTtl(
            string environmentName,
            EphemeralEnvironmentExtendTtlRequestApiModel? request,
            ClaimsPrincipal user);
    }

    public sealed class EphemeralTtlCoordinator : IEphemeralTtlCoordinator
    {
        private readonly IEnvironmentsPersistentSource _environmentsPersistentSource;
        private readonly IEnvironmentTemplatesPersistentSource _environmentTemplatesPersistentSource;
        private readonly IEphemeralAccessAuthorizer _authorizer;
        private readonly Func<DateTimeOffset> _timeProvider;

        public EphemeralTtlCoordinator(
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IEnvironmentTemplatesPersistentSource environmentTemplatesPersistentSource,
            IEphemeralAccessAuthorizer authorizer)
            : this(environmentsPersistentSource, environmentTemplatesPersistentSource, authorizer, timeProvider: null)
        {
        }

        internal EphemeralTtlCoordinator(
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IEnvironmentTemplatesPersistentSource environmentTemplatesPersistentSource,
            IEphemeralAccessAuthorizer authorizer,
            Func<DateTimeOffset>? timeProvider)
        {
            _environmentsPersistentSource = environmentsPersistentSource;
            _environmentTemplatesPersistentSource = environmentTemplatesPersistentSource;
            _authorizer = authorizer;
            _timeProvider = timeProvider ?? (() => DateTimeOffset.UtcNow);
        }

        public EphemeralOutcome<EnvironmentApiModel> ExtendTtl(
            string environmentName,
            EphemeralEnvironmentExtendTtlRequestApiModel? request,
            ClaimsPrincipal user)
        {
            var sanitizedEnvironmentName = environmentName.Trim().ReplaceLineEndings(string.Empty);
            var environment = _environmentsPersistentSource.GetEnvironment(sanitizedEnvironmentName);
            if (environment is null)
            {
                return EphemeralOutcome<EnvironmentApiModel>.NotFound(
                    $"Environment '{sanitizedEnvironmentName}' was not found.");
            }

            if (!environment.IsEphemeral || environment.EnvironmentIsProd)
            {
                return EphemeralOutcome<EnvironmentApiModel>.BadRequest(
                    "Only non-production ephemeral environments can have their TTL extended.");
            }

            if (!_authorizer.CanModifyEnvironment(user, environment.EnvironmentName))
            {
                return EphemeralOutcome<EnvironmentApiModel>.Forbidden();
            }

            if (!TryComputeNewExpiry(environment, request, out var newExpiresAtUtc, out var additionalMinutes))
            {
                return EphemeralOutcome<EnvironmentApiModel>.BadRequest(
                    "Either NewExpiresAtUtc or a positive AdditionalMinutes value must be provided.");
            }

            var template = environment.TemplateId.HasValue
                ? _environmentTemplatesPersistentSource.GetTemplateById(environment.TemplateId.Value)
                : null;
            var maxTtlMinutes = template?.MaxTtlMinutes ?? EphemeralEnvironmentPolicy.MaxTtlMinutes;

            return ApplyExtension(environment, newExpiresAtUtc, maxTtlMinutes, additionalMinutes, user);
        }

        private bool TryComputeNewExpiry(
            EnvironmentApiModel environment,
            EphemeralEnvironmentExtendTtlRequestApiModel? request,
            out DateTime newExpiresAtUtc,
            out int? additionalMinutes)
        {
            additionalMinutes = null;
            if (request?.NewExpiresAtUtc is { } explicitExpiry)
            {
                newExpiresAtUtc = explicitExpiry;
                return true;
            }

            if (request?.AdditionalMinutes is > 0)
            {
                var nowUtc = _timeProvider().UtcDateTime;
                var baseTime = environment.ExpiresAtUtc is { } currentExpiry && currentExpiry > nowUtc
                    ? currentExpiry
                    : nowUtc;
                newExpiresAtUtc = baseTime.AddMinutes(request.AdditionalMinutes.Value);
                additionalMinutes = request.AdditionalMinutes.Value;
                return true;
            }

            newExpiresAtUtc = default;
            return false;
        }

        private EphemeralOutcome<EnvironmentApiModel> ApplyExtension(
            EnvironmentApiModel environment,
            DateTime newExpiresAtUtc,
            int maxTtlMinutes,
            int? additionalMinutes,
            ClaimsPrincipal user)
        {
            try
            {
                var updated = _environmentsPersistentSource.ExtendEphemeralTtl(
                    environment.EnvironmentName,
                    newExpiresAtUtc,
                    maxTtlMinutes,
                    user,
                    environment.EnvironmentId,
                    additionalMinutes);
                return updated is null
                    ? EphemeralOutcome<EnvironmentApiModel>.Conflict(
                        $"Ephemeral environment '{environment.EnvironmentName}' was replaced or deleted before TTL extension could complete.")
                    : EphemeralOutcome<EnvironmentApiModel>.Ok(updated);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                return EphemeralOutcome<EnvironmentApiModel>.BadRequest(ex.Message);
            }
        }
    }
}
