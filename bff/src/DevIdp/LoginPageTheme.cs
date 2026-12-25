using System.Text.RegularExpressions;

namespace DevIdp;

/// <summary>
/// The sign-in form's stylesheet. The colors are the app's own: the build embeds src/styles.css and the
/// two token blocks are read from it here, so rethemeing the app rethemes this page. DevIdp runs on another
/// origin and cannot see a theme picked in the app's settings, so it follows the system preference.
/// </summary>
internal static partial class LoginPageTheme
{
    private static readonly Lazy<string> LazyCss = new(Build);

    public static string Css => LazyCss.Value;

    private static string Build()
    {
        var app = ReadResource("DevIdp.app-styles.css");
        var light = LightTokens().Match(app);
        var dark = DarkTokens().Match(app);
        if (!light.Success || !dark.Success)
        {
            throw new InvalidOperationException(
                "DevIdp reads its colors from src/styles.css, which must keep its theme tokens in a ':root { ... }' and a ':root.dark { ... }' block.");
        }

        return $$"""
            :root {{{light.Groups["tokens"].Value}}}
            @media (prefers-color-scheme: dark) {
            :root {{{dark.Groups["tokens"].Value}}}
            }
            {{ReadResource("DevIdp.LoginPage.css")}}
            """;
    }

    private static string ReadResource(string name)
    {
        using var stream = typeof(LoginPageTheme).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The embedded resource {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [GeneratedRegex(@"^:root\s*\{(?<tokens>[^}]*)\}", RegexOptions.Multiline)]
    private static partial Regex LightTokens();

    [GeneratedRegex(@"^:root\.dark\s*\{(?<tokens>[^}]*)\}", RegexOptions.Multiline)]
    private static partial Regex DarkTokens();
}
