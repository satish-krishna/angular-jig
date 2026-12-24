using System.Net;
using System.Text;
using System.Text.Json;
using AppApi.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace AppApi.Tests;

public class ValidateBodyTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddContractValidation(Path.Combine(AppContext.BaseDirectory, "Contracts"));
        _app = builder.Build();
        _app.MapPost("/widgets", (WidgetWrite body) => Results.Ok(new { body.Name })).ValidateBody("Widget");
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    private async Task<HttpResponseMessage> Post(string json) =>
        await _client.PostAsync("/widgets", new StringContent(json, Encoding.UTF8, "application/json"));

    private static async Task<JsonElement> Errors(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("errors");
    }

    [Fact]
    public async Task Valid_body_reaches_the_handler()
    {
        var response = await Post("""{"name":"w","kind":"gear","power":5,"active":true,"ownerId":null,"tags":[]}""");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("\"name\":\"w\"", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Rule_violation_is_a_validation_problem_keyed_by_json_pointer()
    {
        var errors = await Errors(await Post("""{"name":"w","kind":"gear","power":101,"active":true,"ownerId":null,"tags":[]}"""));

        Assert.True(errors.TryGetProperty("/power", out _));
    }

    [Fact]
    public async Task Body_the_binder_would_choke_on_is_rejected_by_the_schema_first()
    {
        // "nope" is not a WidgetKind. If binding ran first, the framework would answer with its own bare 400.
        var errors = await Errors(await Post("""{"name":"w","kind":"nope","power":5,"active":true,"ownerId":null,"tags":[]}"""));

        Assert.True(errors.TryGetProperty("/kind", out _));
    }

    [Fact]
    public async Task Body_over_the_size_limit_is_413_before_it_is_parsed()
    {
        var name = new string('x', ValidatedBody.MaxBodyBytes);
        var response = await Post($$"""{"name":"{{name}}","kind":"gear","power":5,"active":true,"ownerId":null,"tags":[]}""");

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task Body_over_the_size_limit_without_a_content_length_is_413()
    {
        var name = new string('x', ValidatedBody.MaxBodyBytes);
        var json = $$"""{"name":"{{name}}","kind":"gear","power":5,"active":true,"ownerId":null,"tags":[]}""";
        using var content = new StreamContent(new UnknownLengthStream(Encoding.UTF8.GetBytes(json)));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");

        var response = await _client.PostAsync("/widgets", content);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task Many_unknown_members_yield_a_bounded_error_list()
    {
        var extras = string.Concat(Enumerable.Range(0, 2000).Select(i => $",\"x{i}\":0"));
        var errors = await Errors(await Post($$"""{"name":"w","kind":"gear","power":5,"active":true,"ownerId":null,"tags":[]{{extras}}}"""));

        Assert.True(errors.EnumerateObject().Count() <= ContractValidator.MaxErrors);
    }

    [Fact]
    public async Task Malformed_json_is_a_validation_problem()
    {
        var errors = await Errors(await Post("{not json"));

        Assert.True(errors.TryGetProperty("", out _));
    }

    /// <summary>A body stream that reports no length, so the client sends it chunked, with no Content-Length.</summary>
    private sealed class UnknownLengthStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}
