using System.Net.Http.Headers;
using LawHive.ServiceDefaults;

namespace LawHive.Tests.Shared;

/// <summary>Mints service tokens the way the gateway / sibling services do, for in-process API tests.</summary>
public static class TestAuth
{
    public const string SigningKey = "test-signing-key-for-lawhive-unit-tests-0123456789";

    public static ServiceTokenService Tokens(string key = SigningKey) => new(new ServiceAuthOptions { SigningKey = key });

    public static string Token(string callingService, string? userId, string? name = null, string key = SigningKey) =>
        Tokens(key).Issue(callingService, userId is null ? null : new UserIdentity(userId, name ?? userId, null));

    public static HttpClient Authorize(this HttpClient client, string callingService, string? userId, string? name = null)
    {
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(callingService, userId, name));
        return client;
    }
}
