using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace BetterGenshinImpact.Headless.Server;

/// <summary>
/// 对齐 OK-WW / OK-NTE / M7A / SRAServer / CloudGameManager 的统一响应信封。
/// </summary>
public sealed record ApiEnvelope(bool Success, string Message, object? Data = null)
{
    public static ApiEnvelope Ok(object? data = null, string message = "ok") => new(true, message, data);
    public static ApiEnvelope Fail(string message, object? data = null) => new(false, message, data);
}

public static class HeadlessAuthHelper
{
    public static bool IsAuthorized(HttpRequest request, string configuredToken)
    {
        if (string.IsNullOrWhiteSpace(configuredToken))
        {
            return true;
        }

        var candidate = ExtractToken(request);
        if (string.IsNullOrEmpty(candidate))
        {
            return false;
        }

        var expectedBytes = Encoding.UTF8.GetBytes(configuredToken);
        var actualBytes = Encoding.UTF8.GetBytes(candidate);
        return expectedBytes.Length == actualBytes.Length
               && CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }

    public static string ExtractToken(HttpRequest request)
    {
        if (request.Headers.TryGetValue("Authorization", out var authValues))
        {
            var raw = authValues.ToString().Trim();
            if (raw.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return raw["Bearer ".Length..].Trim();
            }
            if (!string.IsNullOrEmpty(raw))
            {
                return raw;
            }
        }

        if (request.Headers.TryGetValue("X-Access-Token", out var xTok))
        {
            var raw = xTok.ToString().Trim();
            if (!string.IsNullOrEmpty(raw)) return raw;
        }

        if (request.Query.TryGetValue("token", out var qTok))
        {
            var raw = qTok.ToString().Trim();
            if (!string.IsNullOrEmpty(raw)) return raw;
        }

        return string.Empty;
    }
}
