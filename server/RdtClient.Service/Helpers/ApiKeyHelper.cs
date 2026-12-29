using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace RdtClient.Service.Helpers;

public static class ApiKeyHelper
{
    private const String BearerPrefix = "Bearer ";

    public static String Generate()
    {
        return RandomNumberGenerator.GetHexString(32, true);
    }

    public static Boolean IsValid(String? configuredKey, String? presentedKey)
    {
        if (String.IsNullOrWhiteSpace(configuredKey) || String.IsNullOrWhiteSpace(presentedKey))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(configuredKey), Encoding.UTF8.GetBytes(presentedKey));
    }

    public static Boolean HasValidHeader(HttpRequest request, String? configuredKey)
    {
        if (IsValid(configuredKey, request.Headers["X-Api-Key"].ToString()))
        {
            return true;
        }

        var authorization = request.Headers.Authorization.ToString();

        return authorization.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase) && IsValid(configuredKey, authorization[BearerPrefix.Length..].Trim());
    }
}
