using System.Text.Json;

namespace AppApi.Contracts;

/// <summary>Endpoint metadata recording which contract a route validates against; the startup check reads it.</summary>
public sealed record ValidatedBodyMetadata(string Entity);

public static class ValidatedBody
{
    /// <summary>
    /// Validates the JSON request body against the entity's <c>write</c> contract before the handler's parameters are bound,
    /// and answers a 400 RFC 9457 validation problem (errors keyed by JSON pointer) when it does not hold.
    /// </summary>
    public static RouteHandlerBuilder ValidateBody(this RouteHandlerBuilder builder, string entity)
    {
        builder.WithMetadata(new ValidatedBodyMetadata(entity));
        builder.Add(endpoint =>
        {
            var inner = endpoint.RequestDelegate ?? throw new InvalidOperationException("The endpoint has no request delegate to guard.");
            endpoint.RequestDelegate = async context =>
            {
                context.Request.EnableBuffering();
                IReadOnlyDictionary<string, string[]> errors;
                try
                {
                    using var doc = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
                    errors = context.RequestServices.GetRequiredService<ContractValidator>().Validate(entity, doc.RootElement);
                }
                catch (JsonException)
                {
                    errors = new Dictionary<string, string[]> { [""] = ["The request body is not valid JSON."] };
                }

                context.Request.Body.Position = 0;
                if (errors.Count > 0)
                {
                    await TypedResults.ValidationProblem(errors.ToDictionary(e => e.Key, e => e.Value)).ExecuteAsync(context);
                    return;
                }

                await inner(context);
            };
        });
        return builder;
    }
}
