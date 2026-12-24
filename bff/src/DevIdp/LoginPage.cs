using System.Net;
using System.Text;

namespace DevIdp;

/// <summary>
/// The DevIdp sign-in form. Element ids match Keycloak's (#username, #password) so one e2e script
/// can drive either provider; the submit button is #devidp-login.
/// </summary>
internal static class LoginPage
{
    public static string Render(string returnUrl, string? error, IReadOnlyList<DevIdpUser> users)
    {
        var html = new StringBuilder();
        html.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>DevIdp sign-in</title>");
        html.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\"></head><body>");
        html.Append("<main><h1>DevIdp</h1><p>Development-only identity provider. Never use it in production.</p>");

        if (error is not null)
        {
            html.Append("<p role=\"alert\">").Append(WebUtility.HtmlEncode(error)).Append("</p>");
        }

        html.Append("<form method=\"post\" action=\"/account/login\">");
        html.Append("<input type=\"hidden\" name=\"returnUrl\" value=\"").Append(WebUtility.HtmlEncode(returnUrl)).Append("\">");
        html.Append("<p><label for=\"username\">Username</label> <input id=\"username\" name=\"username\" autocomplete=\"username\" required></p>");
        html.Append("<p><label for=\"password\">Password</label> <input id=\"password\" name=\"password\" type=\"password\" autocomplete=\"current-password\" required></p>");
        html.Append("<p><button id=\"devidp-login\" type=\"submit\">Sign in</button></p></form>");

        html.Append("<h2>Test users</h2><ul>");
        foreach (var user in users)
        {
            html.Append("<li>").Append(WebUtility.HtmlEncode(user.Username)).Append(" (")
                .Append(WebUtility.HtmlEncode(string.Join(", ", user.Roles))).Append(")</li>");
        }

        html.Append("</ul></main></body></html>");
        return html.ToString();
    }
}
