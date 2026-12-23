using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LawHive.ServiceDefaults;

/// <summary>
/// Service-to-service trust. Every call into a backend service carries a short-lived HS256 JWT signed with a
/// key shared by the gateway and the services ("ServiceAuth:SigningKey"). The token names the calling service
/// (<c>svc</c>) and, when the call is made on behalf of a person, that person (<c>sub</c>, <c>name</c>, <c>email</c>).
/// </summary>
public sealed class ServiceAuthOptions
{
    public const string Section = "ServiceAuth";

    /// <summary>Shared secret (at least 32 characters, or base64 of at least 32 bytes). Required.</summary>
    public string SigningKey { get; set; } = "";

    /// <summary>Lifetime of minted tokens. Short, because tokens are minted per request.</summary>
    public TimeSpan TokenLifetime { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Accepted clock skew when validating <c>exp</c>/<c>nbf</c>.</summary>
    public TimeSpan ClockSkew { get; set; } = TimeSpan.FromSeconds(30);
}

public static class ServiceClaims
{
    public const string Subject = "sub";
    public const string Name = "name";
    public const string Email = "email";
    /// <summary>The service that minted the token (gateway, documents, agents, ...).</summary>
    public const string CallingService = "svc";
    public const string Gateway = "gateway";
}

public static class ServiceAuthPolicies
{
    /// <summary>Only another backend service may call (not the gateway on behalf of a browser).</summary>
    public const string Internal = "lawhive-internal";
}

/// <summary>The person (if any) on whose behalf a request runs.</summary>
public sealed record UserIdentity(string Id, string? Name, string? Email)
{
    public static UserIdentity? From(ClaimsPrincipal? principal)
    {
        if (principal?.Identity?.IsAuthenticated != true) return null;
        var id = principal.FindFirst(ServiceClaims.Subject)?.Value ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrWhiteSpace(id)) return null;
        return new UserIdentity(id,
            principal.FindFirst(ServiceClaims.Name)?.Value ?? principal.FindFirst(ClaimTypes.Name)?.Value ?? principal.Identity?.Name,
            principal.FindFirst(ServiceClaims.Email)?.Value ?? principal.FindFirst(ClaimTypes.Email)?.Value);
    }

    public string Display => string.IsNullOrWhiteSpace(Name) || Name == Id ? Id : $"{Name} ({Id})";
}

/// <summary>Mints and validates the compact HS256 JWTs used between LawHive services.</summary>
public sealed class ServiceTokenService
{
    public const string Issuer = "lawhive";
    public const string Audience = "lawhive-services";
    private const int MinKeyBytes = 32;

    private readonly byte[] _key;
    private readonly TimeSpan _lifetime;
    private readonly TimeSpan _skew;
    private readonly TimeProvider _time;

    public ServiceTokenService(IOptions<ServiceAuthOptions> options, TimeProvider? time = null)
        : this(options.Value, time) { }

    public ServiceTokenService(ServiceAuthOptions options, TimeProvider? time = null)
    {
        _key = DecodeKey(options.SigningKey);
        _lifetime = options.TokenLifetime <= TimeSpan.Zero ? TimeSpan.FromMinutes(5) : options.TokenLifetime;
        _skew = options.ClockSkew;
        _time = time ?? TimeProvider.System;
    }

    public static byte[] DecodeKey(string? configured)
    {
        if (string.IsNullOrWhiteSpace(configured))
            throw new InvalidOperationException(
                $"{ServiceAuthOptions.Section}:SigningKey is not configured. Every LawHive service (and the gateway) needs the same " +
                "shared secret, e.g. set the environment variable ServiceAuth__SigningKey. scripts/run-all.ps1 generates one in data/service-auth.key.");
        try
        {
            var bytes = Convert.FromBase64String(configured);
            if (bytes.Length >= MinKeyBytes) return bytes;
        }
        catch (FormatException) { /* not base64: use the raw text */ }
        var raw = Encoding.UTF8.GetBytes(configured);
        if (raw.Length < MinKeyBytes) throw new InvalidOperationException($"{ServiceAuthOptions.Section}:SigningKey must be at least {MinKeyBytes} bytes.");
        return raw;
    }

    /// <summary>Generates a random signing key suitable for configuration.</summary>
    public static string GenerateKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(48));

    public string Issue(string callingService, UserIdentity? user)
    {
        var now = _time.GetUtcNow().ToUnixTimeSeconds();
        var payload = new Dictionary<string, object>
        {
            ["iss"] = Issuer,
            ["aud"] = Audience,
            ["iat"] = now,
            ["nbf"] = now,
            ["exp"] = now + (long)_lifetime.TotalSeconds,
            ["jti"] = Guid.NewGuid().ToString("N"),
            [ServiceClaims.CallingService] = callingService
        };
        if (user is not null)
        {
            payload[ServiceClaims.Subject] = user.Id;
            if (!string.IsNullOrWhiteSpace(user.Name)) payload[ServiceClaims.Name] = user.Name;
            if (!string.IsNullOrWhiteSpace(user.Email)) payload[ServiceClaims.Email] = user.Email;
        }
        var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "HS256", typ = "JWT" }));
        var body = Base64Url(JsonSerializer.SerializeToUtf8Bytes(payload));
        var signingInput = $"{header}.{body}";
        return $"{signingInput}.{Base64Url(HMACSHA256.HashData(_key, Encoding.ASCII.GetBytes(signingInput)))}";
    }

    /// <summary>Returns the principal for a valid token, or null with a reason.</summary>
    public ClaimsPrincipal? Validate(string token, out string? failure)
    {
        failure = null;
        var parts = token.Split('.');
        if (parts.Length != 3) { failure = "Malformed token"; return null; }

        byte[] signature;
        JsonElement header, payload;
        try
        {
            signature = FromBase64Url(parts[2]);
            header = JsonDocument.Parse(FromBase64Url(parts[0])).RootElement;
            payload = JsonDocument.Parse(FromBase64Url(parts[1])).RootElement;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            failure = "Malformed token";
            return null;
        }

        // Pin the algorithm: never trust the header to choose it ("alg":"none" etc.).
        if (!header.TryGetProperty("alg", out var alg) || alg.GetString() != "HS256") { failure = "Unsupported algorithm"; return null; }
        var expected = HMACSHA256.HashData(_key, Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"));
        if (!CryptographicOperations.FixedTimeEquals(expected, signature)) { failure = "Invalid signature"; return null; }

        if (Str(payload, "iss") != Issuer || Str(payload, "aud") != Audience) { failure = "Wrong issuer or audience"; return null; }
        var now = _time.GetUtcNow().ToUnixTimeSeconds();
        var skew = (long)_skew.TotalSeconds;
        if (!payload.TryGetProperty("exp", out var exp) || exp.ValueKind != JsonValueKind.Number || exp.GetInt64() + skew < now) { failure = "Token expired"; return null; }
        if (payload.TryGetProperty("nbf", out var nbf) && nbf.ValueKind == JsonValueKind.Number && nbf.GetInt64() - skew > now) { failure = "Token not yet valid"; return null; }
        var svc = Str(payload, ServiceClaims.CallingService);
        if (string.IsNullOrWhiteSpace(svc)) { failure = "Missing calling service"; return null; }

        var claims = new List<Claim> { new(ServiceClaims.CallingService, svc) };
        foreach (var name in new[] { ServiceClaims.Subject, ServiceClaims.Name, ServiceClaims.Email })
        {
            if (Str(payload, name) is { Length: > 0 } value) claims.Add(new Claim(name, value));
        }
        return new ClaimsPrincipal(new ClaimsIdentity(claims, ServiceAuthenticationDefaults.Scheme, ServiceClaims.Name, "role"));
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string s)
    {
        var b = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(b.PadRight(b.Length + (4 - b.Length % 4) % 4, '='));
    }
}

public static class ServiceAuthenticationDefaults
{
    public const string Scheme = "LawHiveService";
}

public sealed class ServiceAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    ServiceTokenService tokens) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (string.IsNullOrEmpty(header)) return Task.FromResult(AuthenticateResult.NoResult());
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return Task.FromResult(AuthenticateResult.Fail("Unsupported authorization scheme"));

        var principal = tokens.Validate(header["Bearer ".Length..].Trim(), out var failure);
        if (principal is null)
        {
            Logger.LogWarning("Rejected service token from {Remote}: {Reason}", Context.Connection.RemoteIpAddress, failure);
            return Task.FromResult(AuthenticateResult.Fail(failure ?? "Invalid token"));
        }
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
    }
}

/// <summary>
/// Attaches a freshly minted service token to outgoing service-to-service calls. When the current request runs on
/// behalf of a user, that user is carried along so downstream services can enforce per-user access.
/// </summary>
public sealed class ServiceTokenHandler(IHttpContextAccessor accessor, ServiceTokenService tokens, ServiceInfo service) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var user = UserIdentity.From(accessor.HttpContext?.User) ?? ServiceUserContext.Current;
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", tokens.Issue(service.Name, user));
        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>User on whose behalf background work runs (no HttpContext).</summary>
public static class ServiceUserContext
{
    private static readonly AsyncLocal<UserIdentity?> CurrentUser = new();
    public static UserIdentity? Current { get => CurrentUser.Value; set => CurrentUser.Value = value; }
}

public sealed class InternalCallerRequirement : IAuthorizationRequirement;

public sealed class InternalCallerHandler : AuthorizationHandler<InternalCallerRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, InternalCallerRequirement requirement)
    {
        var svc = context.User.FindFirst(ServiceClaims.CallingService)?.Value;
        if (!string.IsNullOrEmpty(svc) && svc != ServiceClaims.Gateway) context.Succeed(requirement);
        return Task.CompletedTask;
    }
}
