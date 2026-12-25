using System.Net;
using System.Text.RegularExpressions;
using BffHost.Tests.TestInfrastructure;
using Xunit;

namespace BffHost.Tests;

/// <summary>The DevIdp sign-in form wears the app's theme, read from src/styles.css rather than copied.</summary>
[Trait("Category", "DevIdp")]
public sealed class DevIdpLoginPageTests : IDisposable
{
    private readonly DevIdpTestFactory _idp = new();

    public void Dispose() => _idp.Dispose();

    [Fact]
    public async Task SignInForm_UsesTheAppsLightAndDarkTokens()
    {
        var styles = await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), "src", "styles.css"));
        var light = Token(styles, ":root", "primary");
        var dark = Token(styles, ":root.dark", "primary");
        Assert.NotEqual(light, dark);

        using var browser = _idp.CreateBrowserClient();
        var page = await browser.GetStringAsync("account/login?ReturnUrl=/");

        var darkStart = page.IndexOf("@media (prefers-color-scheme: dark)", StringComparison.Ordinal);
        Assert.True(darkStart > 0, "The page must follow the system's dark preference, as the app does by default.");
        Assert.Contains($"--primary: {light};", page[..darkStart], StringComparison.Ordinal);
        Assert.Contains($"--primary: {dark};", page[darkStart..], StringComparison.Ordinal);
    }

    [Fact]
    public async Task WrongPassword_ShowsTheErrorOnTheThemedForm()
    {
        using var browser = _idp.CreateBrowserClient();

        using var res = await browser.PostAsync(
            "account/login",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["username"] = "commander",
                ["password"] = "wrong",
                ["returnUrl"] = "/\"><script>",
            }));
        var page = await res.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        Assert.Contains("role=\"alert\"", page, StringComparison.Ordinal);
        Assert.Contains("--primary:", page, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>", page, StringComparison.Ordinal);
    }

    private static string Token(string css, string selector, string name)
    {
        var block = Regex.Match(css, "^" + Regex.Escape(selector) + @"\s*\{(?<body>[^}]*)\}", RegexOptions.Multiline);
        return Regex.Match(block.Groups["body"].Value, $@"--{name}:\s*(?<value>[^;]+);").Groups["value"].Value;
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "angular.json")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("No angular.json above the test binaries.");
    }
}
