using System.Net;
using System.Text;

namespace DevIdp;

/// <summary>
/// The DevIdp sign-in form, styled by <see cref="LoginPageTheme"/>. Element ids match Keycloak's
/// (#username, #password) so one e2e script can drive either provider; the submit button is #devidp-login.
/// </summary>
internal static class LoginPage
{
    public static string Render(string returnUrl, string? error, IReadOnlyList<DevIdpUser> users)
    {
        var alert = error is null
            ? string.Empty
            : $"""<p class="login__error" role="alert">{WebUtility.HtmlEncode(error)}</p>""";

        var userItems = new StringBuilder();
        foreach (var user in users)
        {
            userItems.Append("<li class=\"login__user\"><span>").Append(WebUtility.HtmlEncode(user.Username))
                .Append("</span><span class=\"login__user-roles\">").Append(WebUtility.HtmlEncode(user.Name))
                .Append(" (").Append(WebUtility.HtmlEncode(string.Join(", ", user.Roles))).Append(")</span></li>");
        }

        return $"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
              <meta charset="utf-8">
              <title>Sign in - DevIdp</title>
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <meta name="color-scheme" content="light dark">
              <style>{LoginPageTheme.Css}</style>
            </head>
            <body>
              <main class="login">
                <header class="login__header">
                  <span class="login__mark" aria-hidden="true"></span>
                  <h1 class="login__title">Sign in</h1>
                  <p class="login__subtitle">DevIdp is the development-only identity provider. Never use it in production.</p>
                </header>
                {alert}
                <form class="login__form" method="post" action="/account/login">
                  <input type="hidden" name="returnUrl" value="{WebUtility.HtmlEncode(returnUrl)}">
                  <div class="login__field">
                    <label class="login__label" for="username">Username</label>
                    <input class="login__input" id="username" name="username" autocomplete="username" required>
                  </div>
                  <div class="login__field">
                    <label class="login__label" for="password">Password</label>
                    <input class="login__input" id="password" name="password" type="password" autocomplete="current-password" required>
                  </div>
                  <button class="login__submit" id="devidp-login" type="submit">Sign in</button>
                </form>
                <section class="login__users">
                  <h2 class="login__users-title">Test users</h2>
                  <ul class="login__users-list">{userItems}</ul>
                </section>
              </main>
            </body>
            </html>
            """;
    }
}
