using System.Security.Cryptography;
using BffHost.Configuration;
using Microsoft.Extensions.Options;

namespace BffHost.Sessions;

/// <summary>
/// Single choke point for all BFF cookies. Enforces __Host- prefix, HttpOnly,
/// Secure, SameSite=Strict, Path=/, and no Domain attribute on every cookie.
/// </summary>
public sealed class BffCookieService(IOptions<BffOptions> options)
{
    private readonly BffOptions _options = options.Value;

    public string GenerateOpaqueId()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        return Base64UrlEncode(bytes);
    }

    public string GenerateGuestId()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return $"guest_{Base64UrlEncode(bytes)}";
    }

    public string? ReadSessionId(HttpRequest request) =>
        request.Cookies.TryGetValue(_options.CookieSessionName, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;

    public string? ReadTxId(HttpRequest request) =>
        request.Cookies.TryGetValue(_options.CookieTxName, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;

    public void SetSessionCookie(HttpResponse response, string sessionId, DateTimeOffset expiresAt)
    {
        EnsureHostPrefix(_options.CookieSessionName);
        response.Cookies.Append(_options.CookieSessionName, sessionId, new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Strict,
            Path = "/",
            Domain = null,
            IsEssential = true,
            Expires = expiresAt,
        });
    }

    public void ClearSessionCookie(HttpResponse response)
    {
        EnsureHostPrefix(_options.CookieSessionName);
        response.Cookies.Delete(_options.CookieSessionName, new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Strict,
            Path = "/",
            Domain = null,
            IsEssential = true,
        });
    }

    public void SetTxCookie(HttpResponse response, string txId, TimeSpan ttl)
    {
        EnsureHostPrefix(_options.CookieTxName);
        response.Cookies.Append(_options.CookieTxName, txId, new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Strict,
            Path = "/",
            Domain = null,
            IsEssential = true,
            MaxAge = ttl,
        });
    }

    public void ClearTxCookie(HttpResponse response)
    {
        EnsureHostPrefix(_options.CookieTxName);
        response.Cookies.Delete(_options.CookieTxName, new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Strict,
            Path = "/",
            Domain = null,
            IsEssential = true,
        });
    }

    public static bool ConstantTimeEquals(string? left, string? right)
    {
        if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right))
        {
            return false;
        }

        var leftBytes = System.Text.Encoding.UTF8.GetBytes(left);
        var rightBytes = System.Text.Encoding.UTF8.GetBytes(right);
        return leftBytes.Length == rightBytes.Length
            && CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    public static string Base64UrlEncode(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static void EnsureHostPrefix(string cookieName)
    {
        if (!cookieName.StartsWith("__Host-", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Cookie '{cookieName}' must use the '__Host-' prefix.");
        }
    }
}
