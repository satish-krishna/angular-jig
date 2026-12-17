using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);

var idpAuthority = builder.Configuration["Auth:IdpAuthority"] ?? "http://localhost:8080/realms/bff-dev";
var idpAudience = builder.Configuration["Auth:IdpAudience"] ?? "angular-jig-downstream-api";
var allowedAzp = builder.Configuration["Auth:AllowedAzp"] ?? "angular-jig-bff";
var guestIssuer = builder.Configuration["Auth:GuestJwtIssuer"] ?? "https://angular-jig.bff.internal";
var guestAudience = builder.Configuration["Auth:GuestJwtAudience"] ?? "angular-jig-downstream-api";
var requireHttps = builder.Configuration.GetValue("Auth:RequireHttpsMetadata", false);

builder.Services
    .AddAuthentication("IdpBearer")
    .AddJwtBearer("IdpBearer", options =>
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
                var azp = ctx.Principal?.FindFirst("azp")?.Value;
                if (!string.IsNullOrEmpty(allowedAzp)
                    && !string.Equals(azp, allowedAzp, StringComparison.Ordinal))
                {
                    ctx.Fail("Access token 'azp' does not match expected BFF client.");
                    return Task.CompletedTask;
                }

                // Reject machine-only client_credentials tokens on interactive user endpoints.
                var grantType = ctx.Principal?.FindFirst("gty")?.Value;
                if (string.Equals(grantType, "client-credentials", StringComparison.OrdinalIgnoreCase)
                    || string.IsNullOrWhiteSpace(ctx.Principal?.FindFirst("sub")?.Value))
                {
                    ctx.Fail("Interactive user subject required.");
                }

                return Task.CompletedTask;
            },
        };
    })
    .AddJwtBearer("GuestBearer", options =>
    {
        options.RequireHttpsMetadata = requireHttps;
        options.MapInboundClaims = false;
        var guestJwksUri = builder.Configuration["Auth:GuestJwtJwksUri"];
        if (!string.IsNullOrWhiteSpace(guestJwksUri))
        {
            options.MetadataAddress = guestJwksUri;
        }

        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = guestIssuer,
            ValidAudience = guestAudience,
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
        };
    });

builder.Services.AddAuthorizationBuilder()
    .AddPolicy("AuthenticatedUserOnly", policy =>
    {
        policy.AddAuthenticationSchemes("IdpBearer");
        policy.RequireAuthenticatedUser();
    })
    .AddPolicy("AdminCommanderOnly", policy =>
    {
        policy.AddAuthenticationSchemes("IdpBearer");
        policy.RequireAuthenticatedUser();
        policy.RequireRole("commander");
    })
    .AddPolicy("GuestOrUser", policy =>
    {
        policy.AddAuthenticationSchemes("IdpBearer", "GuestBearer");
        policy.RequireAuthenticatedUser();
    });

var notesStore = new ConcurrentDictionary<string, List<string>>(StringComparer.Ordinal);

var app = builder.Build();

app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/api/public/ping", () => Results.Ok(new { status = "ok", service = "SampleDownstreamApi" }));

app.MapGet("/api/ops/profile", (HttpContext ctx, ClaimsPrincipal user) =>
{
    var actorType = user.FindFirst("actor_type")?.Value ?? "authenticated";
    var subject = user.FindFirst("sub")?.Value ?? "unknown";
    return Results.Ok(new
    {
        actorType,
        subject,
        sessionKindHeader = ctx.Request.Headers["X-Bff-Session-Kind"].ToString(),
        receivedCookieHeader = ctx.Request.Headers.ContainsKey("Cookie"),
    });
}).RequireAuthorization("GuestOrUser");

app.MapPost("/api/guest/notes", (ClaimsPrincipal user, NoteRequest req) =>
{
    var actorId = user.FindFirst("sub")?.Value ?? "unknown";
    var list = notesStore.GetOrAdd(actorId, _ => []);
    lock (list)
    {
        list.Add(req.Text);
    }

    return Results.Created("/api/guest/notes", new { actorId, count = list.Count });
}).RequireAuthorization("GuestOrUser");

app.MapGet("/api/ops/assets", (ClaimsPrincipal user) =>
{
    var actorType = user.FindFirst("actor_type")?.Value ?? "authenticated";
    var ownerSub = user.FindFirst("sub")?.Value ?? "unknown";
    var tenantId = user.FindFirst("tenant_id")?.Value;
    var roles = user.FindAll("role").Concat(user.FindAll("roles")).Select(c => c.Value).ToArray();

    // Downstream API filters assets strictly by the verified JWT subject/claims (never by client-supplied IDs).
    var assets = actorType == "guest"
        ? new[] { new { id = $"public-sample-{ownerSub}", owner = ownerSub, scope = "guest" } }
        : new[]
        {
            new { id = $"asset-{ownerSub}-01", owner = ownerSub, scope = "private" },
            new { id = $"asset-{ownerSub}-02", owner = ownerSub, scope = "private" },
        };

    return Results.Ok(new { actorType, ownerSub, tenantId, roles, assets });
}).RequireAuthorization("GuestOrUser");

app.MapGet("/api/admin/secrets", (ClaimsPrincipal user) => Results.Ok(new
{
    subject = user.FindFirst("sub")?.Value,
    clearance = "omega",
})).RequireAuthorization("AdminCommanderOnly");

app.Run();

public sealed record NoteRequest(string Text);
public partial class SampleDownstreamApiProgram;
