using System.Globalization;
using System.Security.Claims;
using OpenAutoMapper.OData;

namespace OpenAutoMapper.Samples.OData.Endpoints;

// What a developer writes: where the tenant comes from. With Auth:Enabled it is the JWT's "tenant" claim (the bearer
// handler builds ctx.User); otherwise, for local development, the X-Tenant header is turned into the same claim.
public static class Tenant
{
    public const string ClaimType = "tenant";

    public static int TenantId(this ClaimsPrincipal user) =>
        int.TryParse(user.FindFirst(ClaimType)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id
            : throw new ODataException(400, "MissingTenant", "No tenant: send the X-Tenant header (or, with Auth:Enabled, a JWT with a 'tenant' claim).");

    /// <summary>Development only (Auth:Enabled=false): X-Tenant: 1 becomes the claim tenant=1.</summary>
    public static IApplicationBuilder UseTenantHeader(this IApplicationBuilder app) => app.Use(static (ctx, next) =>
    {
        if (ctx.Request.Headers["X-Tenant"] is [{ } value])
        {
            ctx.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimType, value)], authenticationType: "X-Tenant"));
        }

        return next(ctx);
    });
}
