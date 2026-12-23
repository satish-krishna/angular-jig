using System.Text.Json;
using Xunit;

namespace BffHost.Tests;

/// <summary>
/// The shipped BffHost appsettings.json is what runs in the dev stack, so the routes the slice
/// schematic upserts for the sample entities are checked in the real file, not in a test-only copy.
/// </summary>
public sealed class GeneratedRoutesTests
{
    [Theory]
    [InlineData("api-heroes-list", "/api/heroes", "GET", "GuestOrAuthenticated")]
    [InlineData("api-heroes-get", "/api/heroes/{id}", "GET", "GuestOrAuthenticated")]
    [InlineData("api-heroes-create", "/api/heroes", "POST", "AuthenticatedOnly")]
    [InlineData("api-heroes-update", "/api/heroes/{id}", "PUT", "AuthenticatedOnly")]
    [InlineData("api-heroes-delete", "/api/heroes/{id}", "DELETE", "AuthenticatedOnly")]
    [InlineData("api-missions-list", "/api/missions", "GET", "GuestOrAuthenticated")]
    [InlineData("api-missions-create", "/api/missions", "POST", "AuthenticatedOnly")]
    [InlineData("api-threats-list", "/api/threats", "GET", "GuestOrAuthenticated")]
    [InlineData("api-threats-delete", "/api/threats/{id}", "DELETE", "AuthenticatedOnly")]
    public void RealAppSettings_ListsTheSampleRouteWithItsPolicy(string routeId, string path, string method, string policy)
    {
        var route = LoadRoutes().Single(r => r.GetProperty("RouteId").GetString() == routeId);

        Assert.Equal(path, route.GetProperty("Path").GetString());
        Assert.Equal(new[] { method }, route.GetProperty("Methods").EnumerateArray().Select(m => m.GetString()).ToArray());
        Assert.Equal(policy, route.GetProperty("Policy").GetString());
    }

    private static JsonElement[] LoadRoutes()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "BffHost", "appsettings.json")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        using var doc = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(dir!.FullName, "src", "BffHost", "appsettings.json")),
            new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
        return doc.RootElement.GetProperty("Bff").GetProperty("ApiRoutes").EnumerateArray().Select(e => e.Clone()).ToArray();
    }
}
