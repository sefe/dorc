using System.Security.Claims;

namespace Dorc.Api.Security
{
    public static class OAuthTokenAuthorization
    {
        public static void NormalizeEntraRoles(ClaimsPrincipal? principal)
        {
            if (principal?.Identity is not ClaimsIdentity identity)
                return;

            var entraRoles = identity.FindAll("roles").Select(c => c.Value).ToList();
            foreach (var role in entraRoles)
            {
                if (!identity.HasClaim("role", role))
                {
                    identity.AddClaim(new Claim("role", role));
                }
            }
        }

        public static bool HasRequiredScope(ClaimsPrincipal user, string requiredScope)
        {
            if (string.IsNullOrWhiteSpace(requiredScope))
                return false;

            return user.FindAll("scope")
                .Concat(user.FindAll("scp"))
                .Any(c =>
                    c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                        .Contains(requiredScope, StringComparer.Ordinal));
        }
    }
}
