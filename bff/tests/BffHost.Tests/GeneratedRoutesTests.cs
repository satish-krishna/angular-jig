using System.Text.Json;
using Xunit;

namespace BffHost.Tests;

/// <summary>
/// The shipped BffHost appsettings.json is what runs in the dev stack, so the routes the slice
/// schematic upserts for every entity spec are checked in the real file, not in a test-only copy.
/// The cases come from specs/*.json, so the test names no entity and passes when there are no specs.
/// </summary>
public sealed class GeneratedRoutesTests
{
    [Fact]
    public void RealAppSettings_ListsTheFiveRoutesOfEverySpecWithTheirPolicies()
    {
        var root = FindRepoRoot();
        var routes = LoadRoutes(root);
        var specsDir = Path.Combine(root, "specs");
        var plurals = Directory.Exists(specsDir)
            ? Directory.GetFiles(specsDir, "*.json").Select(ReadPlural).ToArray()
            : [];

        foreach (var plural in plurals)
        {
            AssertRoute(routes, $"api-{plural}-list", $"/api/{plural}", "GET", "GuestOrAuthenticated");
            AssertRoute(routes, $"api-{plural}-get", $"/api/{plural}/{{id}}", "GET", "GuestOrAuthenticated");
            AssertRoute(routes, $"api-{plural}-create", $"/api/{plural}", "POST", "AuthenticatedOnly");
            AssertRoute(routes, $"api-{plural}-update", $"/api/{plural}/{{id}}", "PUT", "AuthenticatedOnly");
            AssertRoute(routes, $"api-{plural}-delete", $"/api/{plural}/{{id}}", "DELETE", "AuthenticatedOnly");
        }
    }

    private static void AssertRoute(JsonElement[] routes, string routeId, string path, string method, string policy)
    {
        var route = Assert.Single(routes, r => r.GetProperty("RouteId").GetString() == routeId);
        Assert.Equal(path, route.GetProperty("Path").GetString());
        Assert.Equal(new[] { method }, route.GetProperty("Methods").EnumerateArray().Select(m => m.GetString()).ToArray());
        Assert.Equal(policy, route.GetProperty("Policy").GetString());
    }

    private static string ReadPlural(string specFile)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(specFile));
        return doc.RootElement.GetProperty("plural").GetString()!;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "bff", "src", "BffHost", "appsettings.json")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static JsonElement[] LoadRoutes(string root)
    {
        using var doc = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(root, "bff", "src", "BffHost", "appsettings.json")),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
        return doc.RootElement.GetProperty("Bff").GetProperty("ApiRoutes").EnumerateArray().Select(e => e.Clone()).ToArray();
    }
}
