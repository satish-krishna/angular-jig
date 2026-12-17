using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;
using StrictBff.AspNetCore.Configuration;

namespace StrictBff.AspNetCore.Security;

public static class BffClientPartitioning
{
    public static string GetClientPartitionKey(IPAddress? address)
    {
        if (address is null)
        {
            return "unknown";
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return address.ToString();
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = address.GetAddressBytes();
            Array.Clear(bytes, 8, 8); // Mask to /64 prefix
            return $"{new IPAddress(bytes)}/64";
        }

        return address.ToString();
    }
}

/// <summary>
/// Shared IP-partitioned rate limiter for guest session minting across both
/// POST /bff/guest and YARP GuestAutoCreate routes (/api/guest/*).
/// </summary>
public sealed class GuestCreationRateLimiter(IOptions<BffOptions> options) : IDisposable
{
    private readonly PartitionedRateLimiter<string> _limiter = PartitionedRateLimiter.Create<string, string>(
        partitionKey => RateLimitPartition.GetFixedWindowLimiter(
            partitionKey,
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = Math.Max(1, options.Value.RateLimits.GuestPermitLimitPerMinute),
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));

    public bool TryAcquire(IPAddress? remoteIp)
    {
        var key = BffClientPartitioning.GetClientPartitionKey(remoteIp);
        using var lease = _limiter.AttemptAcquire(key, permitCount: 1);
        return lease.IsAcquired;
    }

    public void Dispose() => _limiter.Dispose();
}
