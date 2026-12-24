using AppApi.Contracts;
using AppApi.Auth;
using AppApi.Data;
using AppApi.Endpoints;
using AppApi.Entities;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

// The application's own API. The BFF calls it in two modes (ADR-0004):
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
// HTTPS metadata outside Development unless configuration says otherwise; the dev stack and e2e state false explicitly (DevIdp is plain HTTP).
var requireHttps = builder.Configuration.GetValue("Auth:RequireHttpsMetadata", !builder.Environment.IsDevelopment());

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

builder.Services.AddAuthorizationBuilder().AddAppPolicies();

// Contracts (loaded and checked at startup), storage and entities. Program names no entity: EntityRegistry (generated) registers every IEntityModule.
builder.Services.AddContractValidation();
builder.Services.AddAppDatabase();
EntityRegistry.AddEntities(builder.Services);

var app = builder.Build();

app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/api/public/ping", () => Results.Ok(new { status = "ok", service = "AppApi" }));
app.MapMeEndpoints();

var api = app.MapGroup("/api");
var modules = app.Services.GetServices<IEntityModule>().ToList();
var deleteHandlers = app.Services.GetRequiredService<DeleteHandlerRegistry>();
foreach (var module in modules)
{
    module.RegisterDeleteHandlers(deleteHandlers);
}

foreach (var module in modules)
{
    module.MapEndpoints(api);
}

app.Run();

public partial class AppApiProgram;
