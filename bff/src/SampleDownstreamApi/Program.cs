using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

// A downstream API the BFF calls in two modes (ADR-0004):
//   - a signed-in user's call carries that user's own access token;
//   - a guest's call carries the BFF's client-credentials token: one application, the same for every
//     guest. The API cannot tell guests apart, so for that token it returns only data every guest may see,
//     and endpoints for signed-in users refuse it.
// Both tokens come from the same IdP. The app token is recognized as RFC 9068 describes it: its subject
// is the client itself (sub == azp). DevIdp issues it that way, and the Keycloak realm pins the service
// account's user id to the client id so Keycloak does too.

var builder = WebApplication.CreateBuilder(args);

var idpAuthority = builder.Configuration["Auth:IdpAuthority"] ?? "http://localhost:5100";
var idpAudience = builder.Configuration["Auth:IdpAudience"] ?? "angular-jig-downstream-api";
var allowedAzp = builder.Configuration["Auth:AllowedAzp"] ?? "angular-jig-bff";
var requireHttps = builder.Configuration.GetValue("Auth:RequireHttpsMetadata", false);

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Authority = idpAuthority;
        options.Audience = idpAudience;
        options.RequireHttpsMetadata = requireHttps;
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidAudience = idpAudience,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            RoleClaimType = "roles",
        };
        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = ctx =>
            {
                // Only the BFF may call this API, whether for a user or for itself.
                var azp = ctx.Principal?.FindFirst("azp")?.Value;
                if (!string.Equals(azp, allowedAzp, StringComparison.Ordinal))
                {
                    ctx.Fail("Access token 'azp' does not match the expected BFF client.");
                }
                else if (string.IsNullOrWhiteSpace(ctx.Principal?.FindFirst("sub")?.Value))
                {
                    ctx.Fail("Access token has no subject.");
                }

                return Task.CompletedTask;
            },
        };
    });

builder.Services.AddAuthorizationBuilder()
    // The app check is not redundant with the role: an IdP can grant roles to a service account.
    .AddPolicy("CommanderOnly", policy => policy
        .RequireAuthenticatedUser()
        .RequireAssertion(ctx => !Caller.IsApp(ctx.User))
        .RequireRole("commander"))
    .AddPolicy("AppOrUser", policy => policy.RequireAuthenticatedUser());

var app = builder.Build();

app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/api/public/ping", () => Results.Ok(new { status = "ok", service = "SampleDownstreamApi" }));

app.MapGet("/api/ops/profile", (HttpContext ctx, ClaimsPrincipal user) =>
{
    if (Caller.IsApp(user))
    {
        // The app token speaks for every guest at once: nothing personal to return.
        return Results.Ok(new
        {
            actorType = "application",
            subject = (string?)null,
            sessionKindHeader = ctx.Request.Headers["X-Bff-Session-Kind"].ToString(),
            receivedCookieHeader = ctx.Request.Headers.ContainsKey("Cookie"),
        });
    }

    return Results.Ok(new
    {
        actorType = "user",
        subject = user.FindFirst("sub")?.Value,
        sessionKindHeader = ctx.Request.Headers["X-Bff-Session-Kind"].ToString(),
        receivedCookieHeader = ctx.Request.Headers.ContainsKey("Cookie"),
    });
}).RequireAuthorization("AppOrUser");

app.MapGet("/api/ops/assets", (ClaimsPrincipal user) =>
{
    if (Caller.IsApp(user))
    {
        // Public catalog only: whatever this returns, every guest sees.
        return Results.Ok(new
        {
            actorType = "application",
            ownerSub = (string?)null,
            assets = new[] { new { id = "public-sample-01", owner = (string?)null, scope = "public" } },
        });
    }

    // Assets are filtered strictly by the verified token subject, never by a client-supplied id.
    var ownerSub = user.FindFirst("sub")!.Value;
    return Results.Ok(new
    {
        actorType = "user",
        ownerSub,
        tenantId = user.FindFirst("tenant_id")?.Value,
        roles = user.FindAll("roles").Select(c => c.Value).ToArray(),
        assets = new[]
        {
            new { id = $"asset-{ownerSub}-01", owner = (string?)ownerSub, scope = "private" },
            new { id = $"asset-{ownerSub}-02", owner = (string?)ownerSub, scope = "private" },
        },
    });
}).RequireAuthorization("AppOrUser");

app.MapGet("/api/admin/secrets", (ClaimsPrincipal user) => Results.Ok(new
{
    subject = user.FindFirst("sub")?.Value,
    clearance = "omega",
})).RequireAuthorization("CommanderOnly");

app.Run();

internal static class Caller
{
    /// <summary>True for the BFF's own client-credentials token: its subject is the client (RFC 9068).</summary>
    public static bool IsApp(ClaimsPrincipal user) =>
        user.FindFirst("sub")?.Value is { } sub
        && string.Equals(sub, user.FindFirst("azp")?.Value, StringComparison.Ordinal);
}

public partial class SampleDownstreamApiProgram;
