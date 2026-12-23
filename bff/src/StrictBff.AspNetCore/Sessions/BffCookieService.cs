using System.Security.Cryptography;
using System.Text;
using StrictBff.AspNetCore.Configuration;
using Microsoft.Extensions.Options;

namespace StrictBff.AspNetCore.Sessions;

/// <summary>
/// Single choke point for all BFF cookies. Enforces __Host-Http- prefix, HttpOnly,
/// Secure, SameSite=Strict, Path=/, no Domain attribute, per-transaction cookie names,
/// and exact-name raw Cookie header parsing with duplicate rejection.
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

    public string GenerateTxKey()
    {
        Span<byte> bytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(bytes);
        return Base64UrlEncode(bytes);
    }

    public string GenerateGuestId()
    {
        Span<byte> bytes = stackalloc byte[16]; // 128 bits of randomness
        RandomNumberGenerator.Fill(bytes);
        return $"guest_{Base64UrlEncode(bytes)}";
    }

    public static string GenerateNonce()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return Base64UrlEncode(bytes);
    }

    public static string HashSessionId(string sessionId)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(sessionId), hash);
        return Base64UrlEncode(hash);
    }

    public string BuildTxCookieName(string txKey)
    {
        var name = $"{_options.CookieTxPrefix}{txKey}";
        EnsureHostPrefix(name);
        return name;
    }

    public bool HasDuplicateBffCookies(HttpRequest request)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (name, _) in EnumerateRawCookies(request))
        {
            if (string.Equals(name, _options.CookieSessionName, StringComparison.Ordinal)
                || name.StartsWith(_options.CookieTxPrefix, StringComparison.Ordinal))
            {
                counts[name] = counts.TryGetValue(name, out var c) ? c + 1 : 1;
                if (counts[name] > 1)
                {
                    return true;
                }
            }
        }

        return false;
    }

    public string? ReadSessionId(HttpRequest request) =>
        ReadExactCookie(request, _options.CookieSessionName);

    public string? ReadTxId(HttpRequest request, string txKey) =>
        ReadExactCookie(request, BuildTxCookieName(txKey));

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

    public void SetTxCookie(HttpResponse response, string txKey, string txId, TimeSpan ttl)
    {
        var cookieName = BuildTxCookieName(txKey);
        response.Cookies.Append(cookieName, txId, new CookieOptions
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

    public void ClearTxCookie(HttpResponse response, string txKey)
    {
        var cookieName = BuildTxCookieName(txKey);
        response.Cookies.Delete(cookieName, new CookieOptions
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

        var leftBytes = Encoding.UTF8.GetBytes(left);
        var rightBytes = Encoding.UTF8.GetBytes(right);
        return leftBytes.Length == rightBytes.Length
            && CryptographicOperations.FixedTimeEquals(leftBytes, rightBytes);
    }

    public static string Base64UrlEncode(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static string? ReadExactCookie(HttpRequest request, string exactCookieName)
    {
        string? found = null;
        foreach (var (name, value) in EnumerateRawCookies(request))
        {
            if (string.Equals(name, exactCookieName, StringComparison.Ordinal))
            {
                if (found is not null)
                {
                    return null; // Duplicate rejected defensively.
                }

                found = value;
            }
        }

        return string.IsNullOrWhiteSpace(found) ? null : found;
    }

    private static IEnumerable<(string Name, string Value)> EnumerateRawCookies(HttpRequest request)
    {
        if (!request.Headers.TryGetValue("Cookie", out var cookieHeaders))
        {
            yield break;
        }

        foreach (var header in cookieHeaders)
        {
            if (string.IsNullOrEmpty(header))
            {
                continue;
            }

            foreach (var segment in header.Split(';'))
            {
                var trimmed = segment.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                var eq = trimmed.IndexOf('=');
                if (eq <= 0)
                {
                    continue;
                }

                var name = trimmed[..eq].Trim();
                var value = trimmed[(eq + 1)..].Trim();
                yield return (name, value);
            }
        }
    }

    /// <summary>The prefix every BFF cookie carries (RFC 10017 section 6.1).</summary>
    public const string RequiredPrefix = "__Host-Http-";

    private static void EnsureHostPrefix(string cookieName)
    {
        if (!cookieName.StartsWith(RequiredPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Cookie '{cookieName}' must use the '{RequiredPrefix}' prefix.");
        }
    }
}
