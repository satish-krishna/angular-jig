using Microsoft.AspNetCore.Authorization;

namespace AppApi.Auth;

public static class AppPolicies
{
    /// <summary>Any caller the API accepts: a signed-in user, or the BFF's own application token (a guest).</summary>
    public const string ReadData = "ReadData";

    /// <summary>A signed-in user only. The application token speaks for every guest at once, so it never writes.</summary>
    public const string WriteData = "WriteData";

    public static AuthorizationBuilder AddAppPolicies(this AuthorizationBuilder builder) => builder
        .AddPolicy(ReadData, policy => policy.RequireAuthenticatedUser())
        // The app check is not redundant with any role: an IdP can grant roles to a service account.
        .AddPolicy(WriteData, policy => policy
            .RequireAuthenticatedUser()
            .RequireAssertion(ctx => !Caller.IsApp(ctx.User)));
}
