using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace OpenAutoMapper.Samples.OData.Endpoints;

// What a developer writes: optional JWT bearer authentication (off by default). Auth__Enabled=true and
// Auth__SigningKey (HS256, at least 32 bytes) turn it on; eng/odata-harness/mint-token.py mints a development token.
public static class Auth
{
    public const string TenantPolicy = "tenant";

    public static bool IsEnabled(IConfiguration config) => string.Equals(config["Auth:Enabled"], "true", StringComparison.OrdinalIgnoreCase);

    public static IServiceCollection AddJwtAuth(this IServiceCollection services, IConfiguration config)
    {
        var key = config["Auth:SigningKey"];
        if (key is null || Encoding.UTF8.GetByteCount(key) < 32)
        {
            throw new InvalidOperationException("Auth:Enabled needs Auth:SigningKey (at least 32 bytes).");
        }

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(o =>
            {
                o.MapInboundClaims = false;   // keep the "tenant" claim name as issued
                o.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = config["Auth:Issuer"] ?? "oam-odata-sample",
                    ValidAudience = config["Auth:Audience"] ?? "oam-odata-sample",
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)),
                    ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                };
            });
        services.AddAuthorization(o => o.AddPolicy(TenantPolicy, p => p.RequireAuthenticatedUser().RequireClaim(Tenant.ClaimType)));
        return services;
    }
}
