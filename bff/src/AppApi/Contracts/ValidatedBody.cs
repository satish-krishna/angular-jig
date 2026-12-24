using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

namespace AppApi.Contracts;

/// <summary>Endpoint metadata recording which contract a route validates against; the startup check reads it.</summary>
public sealed record ValidatedBodyMetadata(string Entity);

public static class ValidatedBody
{
    /// <summary>
    /// The largest request body a validated write accepts (256 KiB). A larger one is answered 413 before it is parsed.
    /// It holds a full record of the largest spec the generator takes: 24 text fields at their 2,000-character limit,
    /// at up to 3 bytes of UTF-8 per UTF-16 unit, is 144 KB, which leaves room for JSON escaping.
    /// </summary>
    public const int MaxBodyBytes = 256 * 1024;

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
                if (context.Request.ContentLength > MaxBodyBytes)
                {
                    await TooLarge(context);
                    return;
                }

                // The server's own limit (Kestrel's default is about 30 MB) is lowered for this request,
                // and the buffer refuses to grow past the limit for a body sent without a Content-Length.
                if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } sizeLimit)
                {
                    sizeLimit.MaxRequestBodySize = MaxBodyBytes;
                }

                context.Request.EnableBuffering(bufferThreshold: MaxBodyBytes, bufferLimit: MaxBodyBytes);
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
                catch (Exception e) when (e is IOException or BadHttpRequestException)
                {
                    await TooLarge(context);
                    return;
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

    private static Task TooLarge(HttpContext context) =>
        TypedResults.Problem(
            detail: $"The request body is larger than {MaxBodyBytes} bytes.",
            statusCode: StatusCodes.Status413PayloadTooLarge).ExecuteAsync(context);
}
