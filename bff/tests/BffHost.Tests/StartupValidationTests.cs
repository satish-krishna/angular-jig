using BffHost.Tests.TestInfrastructure;
using Xunit;

namespace BffHost.Tests;

[Trait("Category", "SecurityInvariant")]
public sealed class StartupValidationTests : IAsyncLifetime
{
    private const string DevPlaceholderSecret = "bff-dev-secret-change-in-prod";

    private DownstreamEchoServer _downstream = null!;

    public async Task InitializeAsync()
    {
        _downstream = await DownstreamEchoServer.StartAsync();
    }

    public async Task DisposeAsync()
    {
        await _downstream.DisposeAsync();
    }

    [Theory]
    [InlineData("Production", "")]
    [InlineData("Production", "   ")]
    [InlineData("Development", "")]
    [InlineData("Staging", "")]
    public void Startup_FailsWithoutClientCredential_InEveryEnvironment(string environment, string secret)
    {
        var error = AssertStartupFails(environment, new Dictionary<string, string?>
        {
            ["Bff:Oidc:ClientSecret"] = secret,
        });

        Assert.Contains("Bff:Oidc:ClientSecret", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public void Startup_RejectsDevPlaceholderSecretOutsideDevelopment_RegardlessOfRequireHttpsMetadata(string requireHttpsMetadata)
    {
        var error = AssertStartupFails("Production", new Dictionary<string, string?>
        {
            ["Bff:Oidc:ClientSecret"] = DevPlaceholderSecret,
            ["Bff:Oidc:RequireHttpsMetadata"] = requireHttpsMetadata,
        });

        Assert.Contains("placeholder", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Startup_RejectsRequireHttpsMetadataFalseOutsideDevelopment()
    {
        var error = AssertStartupFails("Production", new Dictionary<string, string?>
        {
            ["Bff:Oidc:RequireHttpsMetadata"] = "false",
        });

        Assert.Contains("RequireHttpsMetadata", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Startup_AllowsPlaceholderSecretAndHttpMetadata_InDevelopment()
    {
        using var factory = new BffTestAppFactory(
            _downstream.BaseUrl,
            extraConfig: new Dictionary<string, string?>
            {
                ["Bff:Oidc:ClientSecret"] = DevPlaceholderSecret,
                ["Bff:Oidc:RequireHttpsMetadata"] = "false",
            },
            environmentName: "Development");

        using var client = factory.CreateHttpsClient();
        Assert.NotNull(client);
    }

    private InvalidOperationException AssertStartupFails(string environment, Dictionary<string, string?> extraConfig)
    {
        using var factory = new BffTestAppFactory(
            _downstream.BaseUrl,
            extraConfig: extraConfig,
            environmentName: environment);

        return Assert.Throws<InvalidOperationException>(() => factory.CreateHttpsClient());
    }
}
