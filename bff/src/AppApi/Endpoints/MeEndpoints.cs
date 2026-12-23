using System.Security.Claims;
using AppApi.Auth;

namespace AppApi.Endpoints;

public static class MeEndpoints
{
    public static IEndpointRouteBuilder MapMeEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/me", (ClaimsPrincipal user) => Results.Ok(new
        {
            actorType = Caller.IsApp(user) ? "application" : "user",
            // The app token speaks for every guest at once: no personal subject to report.
            subject = Caller.IsApp(user) ? null : user.FindFirst("sub")?.Value,
            roles = user.FindAll("roles").Select(c => c.Value).ToArray(),
        })).RequireAuthorization(AppPolicies.ReadData);

        return app;
    }
}
