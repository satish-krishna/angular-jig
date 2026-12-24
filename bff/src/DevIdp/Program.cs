using System.Net;
using System.Security.Claims;
using DevIdp;
using Microsoft.AspNetCore;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace DevIdp;

/// A throwaway OpenID Connect provider for local runs, tests and CI: real protocol handling from
/// OpenIddict, ephemeral keys, in-memory storage, fixed test users. It refuses to start outside
/// Development so it can never be mistaken for a production identity provider.
internal static class Program
{
    private const string LoginCookieScheme = "devidp-login";
    private const string SessionIdClaim = "sid";

    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        if (!builder.Environment.IsDevelopment())
        {
            throw new InvalidOperationException(
                "DevIdp is a development-only identity provider and refuses to start outside the Development environment.");
        }

        builder.Services.Configure<DevIdpOptions>(builder.Configuration.GetSection(DevIdpOptions.SectionName));

        // One database per process: the options callback runs per scope, so the name must be fixed outside it.
        var databaseName = $"devidp-{Guid.NewGuid():N}";
        builder.Services.AddDbContext<DbContext>(db =>
        {
            db.UseInMemoryDatabase(databaseName);
            db.UseOpenIddict();
        });


        builder.Services
            .AddAuthentication(LoginCookieScheme)
            .AddCookie(LoginCookieScheme, cookie =>
            {
                cookie.Cookie.Name = "devidp_login";
                // Strict, like every cookie here: a cross-site arrival from the BFF does not carry an
                // earlier DevIdp login, so each sign-in shows the form. Acceptable for a dev IdP.
                cookie.Cookie.SameSite = SameSiteMode.Strict;
                cookie.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                cookie.LoginPath = "/account/login";
            });

        builder.Services
            .AddOpenIddict()
            .AddCore(core => core.UseEntityFrameworkCore().UseDbContext<DbContext>())
            .AddServer(server =>
            {
                server
                    .SetAuthorizationEndpointUris("connect/authorize")
                    .SetTokenEndpointUris("connect/token")
                    .SetEndSessionEndpointUris("connect/endsession")
                    .SetRevocationEndpointUris("connect/revoke");

                server
                    .AllowAuthorizationCodeFlow()
                    .AllowRefreshTokenFlow()
                    .AllowClientCredentialsFlow()
                    .RequireProofKeyForCodeExchange();

                server.RegisterScopes(Scopes.OpenId, Scopes.Profile, Scopes.Email, Scopes.Roles, Scopes.OfflineAccess);

                // Keys live only for the life of the process; every restart invalidates earlier tokens.
                server.AddEphemeralEncryptionKey().AddEphemeralSigningKey();

                // The downstream API validates access tokens as plain signed JWTs, like it does Keycloak's.
                server.DisableAccessTokenEncryption();

                server.UseAspNetCore()
                    .EnableAuthorizationEndpointPassthrough()
                    .EnableTokenEndpointPassthrough()
                    .EnableEndSessionEndpointPassthrough()
                    .DisableTransportSecurityRequirement();
            });

        // Options are read only after Build(): test hosts apply their configuration overrides at Build().
        builder.Services
            .AddOptions<OpenIddict.Server.OpenIddictServerOptions>()
            .Configure<IOptions<DevIdpOptions>>((server, devIdp) =>
            {
                server.Issuer = new Uri(devIdp.Value.Issuer, UriKind.Absolute);
                server.AccessTokenLifetime = devIdp.Value.AccessTokenLifetime;
            });

        var app = builder.Build();
        var options = app.Services.GetRequiredService<IOptions<DevIdpOptions>>().Value;

        await RegisterClientsAsync(app.Services, options);

        app.UseAuthentication();

        app.MapGet("/", () => Results.Text("DevIdp: development-only OpenID Connect provider. Discovery: /.well-known/openid-configuration"));

        app.MapGet("/account/login", (HttpContext context) =>
            Results.Content(LoginPage.Render(context.Request.Query["ReturnUrl"].ToString(), error: null, options.Users), "text/html"));

        app.MapPost("/account/login", async (HttpContext context) =>
        {
            var form = await context.Request.ReadFormAsync();
            var returnUrl = form["returnUrl"].ToString();
            var user = options.Users.FirstOrDefault(u =>
                string.Equals(u.Username, form["username"].ToString(), StringComparison.Ordinal)
                && string.Equals(u.Password, form["password"].ToString(), StringComparison.Ordinal));

            if (user is null)
            {
                return Results.Content(
                    LoginPage.Render(returnUrl, "Unknown user or wrong password.", options.Users),
                    "text/html",
                    statusCode: (int)HttpStatusCode.Unauthorized);
            }

            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, user.Username), new Claim(SessionIdClaim, Guid.NewGuid().ToString("N"))],
                LoginCookieScheme);
            await context.SignInAsync(LoginCookieScheme, new ClaimsPrincipal(identity));

            // Only ever return to this server, never to an arbitrary URL supplied in the form.
            return Results.Redirect(IsLocalUrl(returnUrl) ? returnUrl : "/");
        });

        app.MapMethods("/connect/authorize", [HttpMethods.Get, HttpMethods.Post], async (HttpContext context) =>
        {
            var request = context.GetOpenIddictServerRequest()
                ?? throw new InvalidOperationException("The OpenID Connect request cannot be retrieved.");

            var login = await context.AuthenticateAsync(LoginCookieScheme);
            var user = login.Succeeded
                ? options.Users.FirstOrDefault(u => u.Username == login.Principal?.Identity?.Name)
                : null;

            if (user is null || request.HasPromptValue(PromptValues.Login))
            {
                var parameters = context.Request.HasFormContentType
                    ? context.Request.Form.Where(p => p.Key != Parameters.Prompt).ToList()
                    : context.Request.Query.Where(p => p.Key != Parameters.Prompt).ToList();

                return Results.Challenge(
                    new AuthenticationProperties { RedirectUri = context.Request.PathBase + context.Request.Path + QueryString.Create(parameters) },
                    [LoginCookieScheme]);
            }

            var identity = CreateUserIdentity(user, request.ClientId!, login.Principal!.FindFirst(SessionIdClaim)?.Value, options.ApiAudience);
            identity.SetScopes(request.GetScopes());
            identity.SetDestinations(GetDestinations);

            return Results.SignIn(new ClaimsPrincipal(identity), properties: null, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        });

        app.MapPost("/connect/token", async (HttpContext context) =>
        {
            var request = context.GetOpenIddictServerRequest()
                ?? throw new InvalidOperationException("The OpenID Connect request cannot be retrieved.");

            if (request.IsClientCredentialsGrantType())
            {
                // The BFF itself, as RFC 9068 shapes it: no user, so the subject is the client. APIs recognize
                // the app token by sub == azp and refuse it on endpoints for signed-in users.
                var identity = new ClaimsIdentity(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme, Claims.Name, Claims.Role);
                identity.SetClaim(Claims.Subject, request.ClientId);
                identity.SetClaim(Claims.AuthorizedParty, request.ClientId);
                var serviceAccountRoles = options.Clients.FirstOrDefault(c => c.ClientId == request.ClientId)?.ServiceAccountRoles ?? [];
                identity.SetClaims("roles", [.. serviceAccountRoles]);
                identity.SetScopes(request.GetScopes());
                identity.SetResources(options.ApiAudience);
                identity.SetDestinations(_ => [Destinations.AccessToken]);
                return Results.SignIn(new ClaimsPrincipal(identity), properties: null, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
            }

            if (request.IsAuthorizationCodeGrantType() || request.IsRefreshTokenGrantType())
            {
                var result = await context.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
                var subject = result.Principal?.GetClaim(Claims.Subject);
                var user = options.Users.FirstOrDefault(u => u.Subject == subject);
                if (user is null)
                {
                    return Results.Forbid(
                        new AuthenticationProperties(new Dictionary<string, string?>
                        {
                            [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.InvalidGrant,
                            [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = "The user no longer exists.",
                        }),
                        [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);
                }

                // Rebuild from the user record so role changes take effect on refresh; keep the original session id.
                var identity = CreateUserIdentity(user, request.ClientId!, result.Principal!.GetClaim(SessionIdClaim), options.ApiAudience);
                identity.SetScopes(result.Principal!.GetScopes());
                identity.SetDestinations(GetDestinations);
                return Results.SignIn(new ClaimsPrincipal(identity), properties: null, OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
            }

            return Results.BadRequest(new { error = Errors.UnsupportedGrantType });
        });

        app.MapMethods("/connect/endsession", [HttpMethods.Get, HttpMethods.Post], async (HttpContext context) =>
        {
            await context.SignOutAsync(LoginCookieScheme);
            return Results.SignOut(
                new AuthenticationProperties { RedirectUri = "/" },
                [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);
        });

        await app.RunAsync();
    }

    private static ClaimsIdentity CreateUserIdentity(DevIdpUser user, string clientId, string? sessionId, string apiAudience)
    {
        var identity = new ClaimsIdentity(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme, Claims.Name, Claims.Role);
        identity.SetClaim(Claims.Subject, user.Subject);
        identity.SetClaim(Claims.Name, user.Name);
        identity.SetClaim(Claims.PreferredUsername, user.Username);
        identity.SetClaim(Claims.Email, user.Email);
        identity.SetClaim(Claims.AuthorizedParty, clientId);
        identity.SetClaims("roles", [.. user.Roles]);
        if (!string.IsNullOrEmpty(sessionId))
        {
            identity.SetClaim(SessionIdClaim, sessionId);
        }

        identity.SetResources(apiAudience);
        return identity;
    }

    private static IEnumerable<string> GetDestinations(Claim claim) => claim.Type switch
    {
        Claims.Name or Claims.PreferredUsername or Claims.Email or "roles" or SessionIdClaim =>
            [Destinations.AccessToken, Destinations.IdentityToken],
        _ => [Destinations.AccessToken],
    };

    // Control characters are rejected too: a browser strips tab and newline from a URL before it
    // resolves it, so '/\t/evil.example' would become the scheme-relative '//evil.example'.
    private static bool IsLocalUrl(string url) =>
        !string.IsNullOrEmpty(url)
        && url.StartsWith('/')
        && !url.StartsWith("//", StringComparison.Ordinal)
        && !url.StartsWith("/\\", StringComparison.Ordinal)
        && !url.Any(char.IsControl);

    private static async Task RegisterClientsAsync(IServiceProvider services, DevIdpOptions options)
    {
        await using var scope = services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>();

        foreach (var client in options.Clients)
        {
            if (string.IsNullOrWhiteSpace(client.ClientId) || string.IsNullOrWhiteSpace(client.ClientSecret))
            {
                throw new InvalidOperationException("Every DevIdp client needs a ClientId and a ClientSecret: the BFF is a confidential client.");
            }

            var descriptor = new OpenIddictApplicationDescriptor
            {
                ClientId = client.ClientId,
                ClientSecret = client.ClientSecret,
                ClientType = ClientTypes.Confidential,
                ConsentType = ConsentTypes.Implicit,
                DisplayName = client.ClientId,
                Permissions =
                {
                    OpenIddictConstants.Permissions.Endpoints.Authorization,
                    OpenIddictConstants.Permissions.Endpoints.Token,
                    OpenIddictConstants.Permissions.Endpoints.EndSession,
                    OpenIddictConstants.Permissions.Endpoints.Revocation,
                    OpenIddictConstants.Permissions.GrantTypes.AuthorizationCode,
                    OpenIddictConstants.Permissions.GrantTypes.RefreshToken,
                    OpenIddictConstants.Permissions.GrantTypes.ClientCredentials,
                    OpenIddictConstants.Permissions.ResponseTypes.Code,
                    OpenIddictConstants.Permissions.Scopes.Profile,
                    OpenIddictConstants.Permissions.Scopes.Email,
                    OpenIddictConstants.Permissions.Scopes.Roles,
                },
                Requirements = { Requirements.Features.ProofKeyForCodeExchange },
            };

            foreach (var uri in client.RedirectUris)
            {
                descriptor.RedirectUris.Add(new Uri(uri, UriKind.Absolute));
            }

            foreach (var uri in client.PostLogoutRedirectUris)
            {
                descriptor.PostLogoutRedirectUris.Add(new Uri(uri, UriKind.Absolute));
            }

            await manager.CreateAsync(descriptor);
        }
    }
}
