using Dorc.Api.Interfaces;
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
        private const string AuthorizedPartyClaimType = "azp";
        private const string ApplicationIdClaimType = "appid";
        private const string ScopeClaimType = "scp";
        private const string TokenTypeClaimType = "idtyp";
        private const string AppTokenType = "app";
        private readonly IUserGroupReader _userGroupReader;

        public OAuthClaimsPrincipalReader(IUserGroupReader userGroupReader)
        {
            _userGroupReader = userGroupReader;
        }

        private ClaimsPrincipal GetClaimsPrincipal(IPrincipal user)
        {
            return user as ClaimsPrincipal ?? throw new ArgumentException("user is not a ClaimsPrincipal");
        }

        internal static bool IsM2MAuthentication(ClaimsPrincipal? user)
        {
            if (string.Equals(user?.FindFirst(M2MClaimType)?.Value, "true", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(user?.FindFirst(TokenTypeClaimType)?.Value, AppTokenType, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var hasApplicationIdentity = user?.HasClaim(claim =>
                claim.Type is ClientIdClaimType or AuthorizedPartyClaimType or ApplicationIdClaimType) == true;
            return !string.IsNullOrEmpty(user?.FindFirst(PidClaimType)?.Value) &&
                   user.FindFirst(ScopeClaimType) == null &&
                   hasApplicationIdentity;
        }

        private string GetClientId(ClaimsPrincipal user)
        {
            return user?.FindFirst(ClientIdClaimType)?.Value ??
                   user?.FindFirst(AuthorizedPartyClaimType)?.Value ??
                   user?.FindFirst(ApplicationIdClaimType)?.Value ??
                   string.Empty;
        }

        public string GetUserName(IPrincipal user)
        {
            var cUser = GetClaimsPrincipal(user);
            return IsM2MAuthentication(cUser) ? GetM2MUserId(cUser) : (user?.Identity?.Name ?? string.Empty);
        }

        public string GetUserFullDomainName(IPrincipal user)
        {
            var claimsPrincipal = GetClaimsPrincipal(user);

            // App-only tokens use the service-principal object ID; legacy M2M tokens fall back to client_id.
            if (IsM2MAuthentication(claimsPrincipal))
            {
                return GetM2MUserId(claimsPrincipal);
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
                return GetM2MUserId(claimsPrincipal);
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
            return IsM2MAuthentication(cUser) ? GetM2MUserId(cUser) : (GetSamAccountName(cUser) ?? GetUserEmail(cUser));
        }

        public string GetUserEmail(ClaimsPrincipal user)
        {
            return user.FindFirst(EmailClaimType)?.Value ?? string.Empty;
        }

        public string GetUserId(ClaimsPrincipal user)
        {
            return IsM2MAuthentication(user) ? GetM2MUserId(user) : (user?.FindFirst(PidClaimType)?.Value ?? string.Empty);
        }

        private string GetM2MUserId(ClaimsPrincipal user)
        {
            return user?.FindFirst(PidClaimType)?.Value ?? GetClientId(user);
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

        public List<string> GetSidsForUser(IPrincipal user)
        {
            var cUser = GetClaimsPrincipal(user);
            
            if (IsM2MAuthentication(cUser))
            {
                return new List<string> { GetM2MUserId(cUser) };
            }

            var pids = new List<string>(_userGroupReader.GetSidsForUser(GetUserId(cUser)));

            // add samAccountName as one of pids for backward compatibility with AD
            var samAccountName = cUser?.FindFirst(SamAccountNameClaimType)?.Value;
            if (!String.IsNullOrEmpty(samAccountName)) 
                pids.Add(samAccountName);

            return pids;
        }
    }
}
