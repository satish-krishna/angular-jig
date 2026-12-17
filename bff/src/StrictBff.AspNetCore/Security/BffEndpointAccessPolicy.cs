namespace StrictBff.AspNetCore.Security;

public enum UiAccessPolicy
{
    UiXhr,
    ExceptionSpaStatic,
    ExceptionLoginNavigation,
    ExceptionOidcCallbackArrival,
    ExceptionCallbackScript,
    ExceptionBackchannelLogout,
}

public sealed record BffEndpointAccessMetadata(UiAccessPolicy Policy, string Reason);

public static class BffEndpointAccessExtensions
{
    public static TBuilder RequireUiXhr<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.WithMetadata(new BffEndpointAccessMetadata(
            UiAccessPolicy.UiXhr,
            "UI-only XHR endpoint requiring X-CSRF: 1, Sec-Fetch-Site: same-origin, Sec-Fetch-Dest: empty, and Origin on mutations."));
        return builder;
    }

    public static TBuilder AllowProtocolException<TBuilder>(
        this TBuilder builder,
        UiAccessPolicy exceptionPolicy,
        string reason)
        where TBuilder : IEndpointConventionBuilder
    {
        if (exceptionPolicy == UiAccessPolicy.UiXhr)
        {
            throw new ArgumentException("Use RequireUiXhr() for UI XHR endpoints.", nameof(exceptionPolicy));
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ArgumentException("Protocol exceptions must document their rationale.", nameof(reason));
        }

        builder.WithMetadata(new BffEndpointAccessMetadata(exceptionPolicy, reason));
        return builder;
    }
}
