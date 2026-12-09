using Dorc.Api.Interfaces;
using Dorc.Core.Configuration;
using Dorc.PersistentData;
using System.Security.Claims;
using System.Security.Principal;

namespace Dorc.Api.Security
{
    public class OAuthClaimsPrincipalReader : IClaimsPrincipalReader
    {
        private const string EmailClaimType = "email";
        private const string PidClaimType = "oid";
        private const string SamAccountNameClaimType = "samAccountName";
        private const string M2MClaimType = "m2m";
        private const string ClientIdClaimType = "client_id";
        private readonly IUserGroupReader _userGroupReader;
        private readonly IConfigurationSettings? _config;

        public OAuthClaimsPrincipalReader(IUserGroupReader userGroupReader, IConfigurationSettings? config = null)
        {
            _userGroupReader = userGroupReader;
            _config = config;
        }

        private ClaimsPrincipal GetClaimsPrincipal(IPrincipal user)
        {
            return user as ClaimsPrincipal ?? throw new ArgumentException("user is not a ClaimsPrincipal");
        }

        private bool IsM2MAuthentication(ClaimsPrincipal user)
        {
            return user?.FindFirst(M2MClaimType)?.Value?.ToLower() == "true";
        }

        private string GetClientId(ClaimsPrincipal user)
        {
            return user?.FindFirst(ClientIdClaimType)?.Value ?? string.Empty;
        }

        public string GetUserName(IPrincipal user)
        {
            var cUser = GetClaimsPrincipal(user);
            return IsM2MAuthentication(cUser) ? GetClientId(cUser) : (user?.Identity?.Name ?? string.Empty);
        }

        public string GetUserFullDomainName(IPrincipal user)
        {
            var claimsPrincipal = GetClaimsPrincipal(user);

            // for M2M authentication, we return the client ID as the name
            if (IsM2MAuthentication(claimsPrincipal))
            {
                return GetClientId(claimsPrincipal);
            }

            // for normal Oauth user return the email (ideally UPN but token does not have it yet)
            var email = GetUserEmail(claimsPrincipal);
            if (!string.IsNullOrEmpty(email))
            {
                return email;
            }

            // if the email is not available (for test users for example) - return the SamAccountName if it exists or just the user name
            return GetSamAccountName(claimsPrincipal) ?? GetUserName(user);
        }

        /// <summary>
        /// Returns a privacy-safe identifier for the user suitable for logging/auditing.
        /// Prefers non-PII stable identifiers over email addresses.
        /// </summary>
        public string GetUserSafeIdentifier(IPrincipal user)
        {
            var claimsPrincipal = GetClaimsPrincipal(user);

            if (IsM2MAuthentication(claimsPrincipal))
            {
                return GetClientId(claimsPrincipal);
            }

            var userId = GetUserId(claimsPrincipal);
            if (!string.IsNullOrEmpty(userId))
            {
                return userId;
            }

            var samAccountName = GetSamAccountName(claimsPrincipal);
            if (!string.IsNullOrEmpty(samAccountName))
            {
                return samAccountName;
            }

            var email = GetUserEmail(claimsPrincipal);
            if (!string.IsNullOrEmpty(email))
            {
                return RedactEmail(email);
            }

            return GetUserName(user);
        }

        public string GetUserLogin(IPrincipal user)
        {
            var cUser = GetClaimsPrincipal(user);
            return IsM2MAuthentication(cUser) ? GetClientId(cUser) : (GetSamAccountName(cUser) ?? GetUserEmail(cUser));
        }

        public string GetUserEmail(ClaimsPrincipal user)
        {
            return user.FindFirst(EmailClaimType)?.Value ?? string.Empty;
        }

        public string GetUserId(ClaimsPrincipal user)
        {
            if (IsM2MAuthentication(user))
            {
                return GetClientId(user);
            }

            if (_config?.GetIsUseAdAsSearcher() == true && _config.GetIsUseAdSidsForAccessControl())
            {
                var login = GetUserLogin(user);
                if (!string.IsNullOrWhiteSpace(login))
                {
                    var principal = _userGroupReader.FindByName(login);
                    if (!string.IsNullOrWhiteSpace(principal?.OnPremisesSid))
                    {
                        return principal.OnPremisesSid;
                    }
                }
            }

            return user?.FindFirst(PidClaimType)?.Value ?? string.Empty;
        }

        private string? GetSamAccountName(ClaimsPrincipal user)
        {
            return user?.FindFirst(SamAccountNameClaimType)?.Value;
        }

        private static string RedactEmail(string email)
        {
            if (string.IsNullOrEmpty(email))
            {
                return string.Empty;
            }

            var atIndex = email.IndexOf('@');
            if (atIndex <= 1)
            {
                return "REDACTED";
            }

            return email[0] + new string('*', atIndex - 1) + email.Substring(atIndex);
        }

        public List<string> GetIdentifiersForUser(IPrincipal user)
        {
            var cUser = GetClaimsPrincipal(user);
            
            if (IsM2MAuthentication(cUser))
            {
                return new List<string> { GetClientId(cUser) };
            }

            var oid = cUser?.FindFirst(PidClaimType)?.Value ?? string.Empty;
            var login = GetUserLogin(cUser);
            var lookupKey = _config?.GetIsUseAdAsSearcher() == true
                ? (!string.IsNullOrWhiteSpace(login) ? login : oid)
                : (!string.IsNullOrWhiteSpace(oid) ? oid : login);
            var pids = new List<string>(_userGroupReader.GetIdentifiersForUser(lookupKey));

            // add samAccountName as one of pids for backward compatibility with AD
            var samAccountName = cUser?.FindFirst(SamAccountNameClaimType)?.Value;
            if (!String.IsNullOrEmpty(samAccountName)) 
                pids.Add(samAccountName);

            return pids;
        }
    }
}
