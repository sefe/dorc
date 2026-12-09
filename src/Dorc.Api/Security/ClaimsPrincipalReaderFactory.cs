using Dorc.Api.Interfaces;
using Dorc.Core.Configuration;
using Dorc.PersistentData;
using System.Security.Claims;
using System.Security.Principal;

namespace Dorc.Api.Security
{
    // Post-S-007, only OAuth bearer tokens are supported (WinAuth/Negotiate removed per
    // HLPS Scope E), while this factory remains registered so IsUseAdSidsForAccessControl
    // continues to resolve AD SIDs during migration from combined mode.
    public class ClaimsPrincipalReaderFactory : IClaimsPrincipalReader
    {
        private readonly IConfigurationSettings _config;
        private readonly IUserGroupReader _adUserGroupsReader;
        private readonly OAuthClaimsPrincipalReader _oauthReader;

        public ClaimsPrincipalReaderFactory(
            IConfigurationSettings config,
            IHttpContextAccessor httpContextAccessor,
            IUserGroupReader userGroupReader)
        {
            _config = config;
            _adUserGroupsReader = userGroupReader;
            _oauthReader = new OAuthClaimsPrincipalReader(userGroupReader);
        }

        public string GetUserName(IPrincipal user) => _oauthReader.GetUserName(user);

        public string GetUserId(ClaimsPrincipal user)
        {
            if (_config.GetIsUseAdSidsForAccessControl() && !IsM2MAuthentication(user))
            {
                var login = GetUserLogin(user);
                if (string.IsNullOrWhiteSpace(login))
                {
                    return _oauthReader.GetUserId(user);
                }

                var data = _adUserGroupsReader.GetUserData(login);
                return string.IsNullOrWhiteSpace(data?.Sid)
                    ? _oauthReader.GetUserId(user)
                    : data.Sid;
            }
            return _oauthReader.GetUserId(user);
        }

        public string GetUserLogin(IPrincipal user) => _oauthReader.GetUserLogin(user);

        public string GetUserFullDomainName(IPrincipal user) => _oauthReader.GetUserFullDomainName(user);

        public string GetUserSafeIdentifier(IPrincipal user) => _oauthReader.GetUserSafeIdentifier(user);

        public string GetUserEmail(ClaimsPrincipal user) => _oauthReader.GetUserEmail(user);

        public List<string> GetSidsForUser(IPrincipal user)
        {
            if (_config.GetIsUseAdSidsForAccessControl() && !IsM2MAuthentication(user))
            {
                var login = GetUserLogin(user);
                if (string.IsNullOrWhiteSpace(login))
                {
                    return _oauthReader.GetSidsForUser(user);
                }

                return _adUserGroupsReader.GetSidsForUser(login);
            }
            return _oauthReader.GetSidsForUser(user);
        }

        private static bool IsM2MAuthentication(IPrincipal user)
        {
            return user is ClaimsPrincipal claimsPrincipal &&
                   string.Equals(claimsPrincipal.FindFirstValue("m2m"), "true", StringComparison.OrdinalIgnoreCase);
        }
    }
}
