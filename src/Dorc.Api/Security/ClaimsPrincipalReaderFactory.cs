using Dorc.Api.Interfaces;
using Dorc.Core.Configuration;
using Dorc.PersistentData;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using System.Security.Claims;
using System.Security.Principal;

namespace Dorc.Api.Security
{
    public class ClaimsPrincipalReaderFactory : IClaimsPrincipalReader
    {
        private readonly IHttpContextAccessor _httpContextAccessor;
        private readonly IConfigurationSettings _config;
        private readonly IUserGroupReader _adUserGroupsReader;
        private readonly OAuthClaimsPrincipalReader _oauthReader;
        private readonly WinAuthClaimsPrincipalReader _winAuthReader;

        public ClaimsPrincipalReaderFactory(
            IConfigurationSettings config,
            IHttpContextAccessor httpContextAccessor,
            IUserGroupsReaderFactory userGroupsReaderFactory
            )
        {
            _httpContextAccessor = httpContextAccessor;
            _config = config;

            _adUserGroupsReader = userGroupsReaderFactory.GetWinAuthUserGroupsReader();

            _oauthReader = new OAuthClaimsPrincipalReader(
                userGroupsReaderFactory.GetOAuthUserGroupsReader(),
                config.GetOAuthOnPremisesAccountClaimType());
            _winAuthReader = new WinAuthClaimsPrincipalReader(_adUserGroupsReader);
        }

        public string GetUserName(IPrincipal user)
        {
            var reader = ResolveReader();
            return reader.GetUserName(user);
        }

        public string GetUserId(ClaimsPrincipal user)
        {
            if (_config.GetIsUseAdSidsForAccessControl() && !IsM2MAuthentication(user))
            {
                var accountName = IsOAuthRequest()
                    ? _oauthReader.GetOnPremisesAccountName(user)
                    : _winAuthReader.GetUserLogin(user);
                return string.IsNullOrWhiteSpace(accountName)
                    ? string.Empty
                    : _adUserGroupsReader.GetSidsForUser(accountName).FirstOrDefault() ?? string.Empty;
            }

            var reader = ResolveReader();
            return reader.GetUserId(user);
        }

        public string GetUserLogin(IPrincipal user)
        {
            var reader = ResolveReader();
            return reader.GetUserLogin(user);
        }

        public string GetUserFullDomainName(IPrincipal user)
        {
            var reader = ResolveReader();
            return reader.GetUserFullDomainName(user);
        }

        public string GetUserSafeIdentifier(IPrincipal user)
        {
            var reader = ResolveReader();
            return reader.GetUserSafeIdentifier(user);
        }

        public string GetUserEmail(ClaimsPrincipal user)
        {
            var reader = ResolveReader();
            return reader.GetUserEmail(user);
        }

        private IClaimsPrincipalReader ResolveReader()
        {
            var httpContext = _httpContextAccessor.HttpContext;

            var scheme = httpContext.GetAuthenticationScheme();
            if (scheme == JwtBearerDefaults.AuthenticationScheme)
            {
                return _oauthReader; // Use OAuth reader
            }

            return _winAuthReader; // Fallback to WinAuth reader
        }

        public List<string> GetSidsForUser(IPrincipal user)
        {
            if (_config.GetIsUseAdSidsForAccessControl() &&
                IsOAuthRequest() &&
                user is ClaimsPrincipal claimsPrincipal &&
                !IsM2MAuthentication(claimsPrincipal))
            {
                var accountName = _oauthReader.GetOnPremisesAccountName(claimsPrincipal);
                return string.IsNullOrWhiteSpace(accountName)
                    ? new List<string>()
                    : _adUserGroupsReader.GetSidsForUser(accountName);
            }

            var reader = ResolveReader();
            return reader.GetSidsForUser(user);
        }

        private static bool IsM2MAuthentication(IPrincipal user)
        {
            return user is ClaimsPrincipal claimsPrincipal &&
                   OAuthClaimsPrincipalReader.IsM2MAuthentication(claimsPrincipal);
        }

        private bool IsOAuthRequest()
        {
            return _httpContextAccessor.HttpContext?.GetAuthenticationScheme() == JwtBearerDefaults.AuthenticationScheme;
        }
    }
}
