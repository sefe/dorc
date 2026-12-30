using Microsoft.IdentityModel.Tokens;

namespace Dorc.Api.Security;

internal static class OAuthJwtBearerConfiguration
{
    internal static TokenValidationParameters CreateTokenValidationParameters(string? authority, string audience)
    {
        return new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = authority,
            ValidateAudience = true,
            ValidAudience = audience,
            ValidateLifetime = true,
            RoleClaimType = "roles",
            NameClaimType = "name"
        };
    }
}
