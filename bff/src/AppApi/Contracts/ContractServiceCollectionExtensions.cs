using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;

namespace AppApi.Contracts;

public static class ContractServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="ContractValidator"/> and a startup check. The check loads every contract eagerly, so a malformed file
    /// stops the host naming the file, and fails when a route calls <c>ValidateBody("X")</c> for an entity with no contract.
    /// Zero contracts is legal (a template with its samples deleted has none).
    /// </summary>
    /// <param name="directory">Defaults to <c>Contracts</c> next to the assembly.</param>
    public static IServiceCollection AddContractValidation(this IServiceCollection services, string? directory = null)
    {
        services.AddSingleton(_ => new ContractValidator(directory ?? Path.Combine(AppContext.BaseDirectory, "Contracts")));
        services.AddSingleton<IStartupFilter, ContractStartupCheck>();
        return services;
    }

    /// <summary>
    /// Runs when the pipeline is built, after the app's routes are mapped, and before the server accepts a request. A hosted service
    /// cannot do this: it starts before the DI-visible endpoint data source includes a minimal-API app's routes.
    /// </summary>
    private sealed class ContractStartupCheck : IStartupFilter
    {
        // The key ASP.NET Core itself uses to hand the route builder to later pipeline stages; WebApplication depends on it.
        private const string EndpointRouteBuilderKey = "__EndpointRouteBuilder";

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            next(app);

            var validator = app.ApplicationServices.GetRequiredService<ContractValidator>();
            if (app.Properties.TryGetValue(EndpointRouteBuilderKey, out var value) && value is IEndpointRouteBuilder routes)
            {
                foreach (var endpoint in routes.DataSources.SelectMany(d => d.Endpoints))
                {
                    var meta = endpoint.Metadata.GetMetadata<ValidatedBodyMetadata>();
                    if (meta is null || validator.Entities.Contains(meta.Entity))
                    {
                        continue;
                    }

                    var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods;
                    var route = $"{(methods is null ? "*" : string.Join(",", methods))} {(endpoint as RouteEndpoint)?.RoutePattern.RawText ?? endpoint.DisplayName}";
                    throw new InvalidOperationException(
                        $"Route '{route}' validates its body against entity '{meta.Entity}', but no contract for it was loaded from '{validator.Directory}'. Known: {string.Join(", ", validator.Entities)}.");
                }
            }
        };
    }
}
