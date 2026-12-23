using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using LawHive.ServiceDefaults;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace LawHive.Gateway;

/// <summary>"Authentication" section of the gateway configuration.</summary>
public sealed class GatewayAuthOptions
{
    public const string Section = "Authentication";

    public OidcOptions Oidc { get; set; } = new();
    public DevLoginOptions DevLogin { get; set; } = new();
    public TimeSpan SessionLifetime { get; set; } = TimeSpan.FromHours(8);

    public sealed class OidcOptions
    {
        /// <summary>Issuer URL, e.g. https://login.microsoftonline.com/{tenant}/v2.0. Setting it enables OIDC login.</summary>
        public string? Authority { get; set; }
        public string? ClientId { get; set; }
        public string? ClientSecret { get; set; }
        public string[] Scopes { get; set; } = ["openid", "profile", "email"];
        public bool RequireHttpsMetadata { get; set; } = true;
    }

    /// <summary>Local username/password login for development only. Ignored when OIDC is configured.</summary>
    public sealed class DevLoginOptions
    {
        public bool Enabled { get; set; }
        public List<DevUser> Users { get; set; } = [];
    }

    public sealed class DevUser
    {
        public string UserName { get; set; } = "";
        public string? DisplayName { get; set; }
        public string? Email { get; set; }
        public string Password { get; set; } = "";
    }

    public bool UseOidc => !string.IsNullOrWhiteSpace(Oidc.Authority);
}

public static class GatewayAuth
{
    /// <summary>Header the web UI sends on state-changing API calls; cross-site forms cannot set it (CSRF defence).</summary>
    public const string CsrfHeader = "X-LawHive-Request";

    public static WebApplicationBuilder AddGatewayAuthentication(this WebApplicationBuilder builder)
    {
        var options = builder.Configuration.GetSection(GatewayAuthOptions.Section).Get<GatewayAuthOptions>() ?? new GatewayAuthOptions();
        builder.Services.Configure<GatewayAuthOptions>(builder.Configuration.GetSection(GatewayAuthOptions.Section));

        if (!options.UseOidc && !options.DevLogin.Enabled)
            throw new InvalidOperationException(
                "No login method configured. Set Authentication:Oidc:Authority/ClientId (production) or enable " +
                "Authentication:DevLogin for local development (scripts/run-all.ps1 runs in the Development environment, which does).");
        if (!options.UseOidc && options.DevLogin.Users.Count == 0)
            throw new InvalidOperationException("Authentication:DevLogin is enabled but no Users are configured.");

        var auth = builder.Services.AddAuthentication(o =>
        {
            o.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            if (options.UseOidc) o.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
        });

        auth.AddCookie(o =>
        {
            o.Cookie.Name = "lawhive.auth";
            o.Cookie.HttpOnly = true;
            o.Cookie.SameSite = SameSiteMode.Lax;
            o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            o.ExpireTimeSpan = options.SessionLifetime;
            o.SlidingExpiration = true;
            o.LoginPath = "/auth/login";
            o.LogoutPath = "/auth/logout";
            o.Events.OnRedirectToLogin = ctx => ApiAware(ctx, StatusCodes.Status401Unauthorized);
            o.Events.OnRedirectToAccessDenied = ctx => ApiAware(ctx, StatusCodes.Status403Forbidden);
        });

        if (options.UseOidc)
        {
            auth.AddOpenIdConnect(o =>
            {
                o.Authority = options.Oidc.Authority;
                o.ClientId = options.Oidc.ClientId;
                o.ClientSecret = options.Oidc.ClientSecret;
                o.ResponseType = OpenIdConnectResponseType.Code;
                o.UsePkce = true;
                o.SaveTokens = false;              // the gateway never forwards IdP tokens; it mints its own service tokens
                o.GetClaimsFromUserInfoEndpoint = true;
                o.MapInboundClaims = false;        // keep "sub", "name", "email" as issued
                o.RequireHttpsMetadata = options.Oidc.RequireHttpsMetadata;
                o.TokenValidationParameters.NameClaimType = ServiceClaims.Name;
                o.Scope.Clear();
                foreach (var scope in options.Oidc.Scopes) o.Scope.Add(scope);
                o.CallbackPath = "/auth/signin-oidc";
                o.SignedOutCallbackPath = "/auth/signout-callback-oidc";
            });
        }

        builder.Services.AddAuthorization();
        return builder;
    }

    private static Task ApiAware(RedirectContext<CookieAuthenticationOptions> ctx, int status)
    {
        if (IsApi(ctx.Request)) ctx.Response.StatusCode = status;
        else ctx.Response.Redirect(ctx.RedirectUri);
        return Task.CompletedTask;
    }

    public static bool IsApi(HttpRequest request) => request.Path.StartsWithSegments("/api");

    private static bool IsPublic(PathString path) =>
        path.StartsWithSegments("/auth") || path == "/alive" || path == "/health" || path == "/app.css" || path == "/favicon.ico";

    /// <summary>Everything except the login endpoints and health probes requires a signed-in user.</summary>
    public static WebApplication UseGatewayAuthentication(this WebApplication app)
    {
        app.UseAuthentication();
        app.UseAuthorization();
        app.Use(async (context, next) =>
        {
            if (IsPublic(context.Request.Path))
            {
                await next(context);
                return;
            }
            if (context.User.Identity?.IsAuthenticated != true || UserIdentity.From(context.User) is null)
            {
                if (IsApi(context.Request))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
                var returnUrl = context.Request.PathBase + context.Request.Path + context.Request.QueryString;
                context.Response.Redirect("/auth/login?returnUrl=" + Uri.EscapeDataString(returnUrl));
                return;
            }
            if (IsApi(context.Request) && !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method)
                && !HttpMethods.IsOptions(context.Request.Method) && !context.Request.Headers.ContainsKey(CsrfHeader))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsync($"Missing {CsrfHeader} header");
                return;
            }
            await next(context);
        });
        return app;
    }

    public static void MapAuthEndpoints(this WebApplication app)
    {
        var options = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<GatewayAuthOptions>>().Value;
        var group = app.MapGroup("/auth");

        group.MapGet("/login", (HttpContext context, string? returnUrl, string? error) =>
        {
            var target = SafeReturnUrl(returnUrl);
            if (options.UseOidc)
                return Results.Challenge(new AuthenticationProperties { RedirectUri = target }, [OpenIdConnectDefaults.AuthenticationScheme]);
            return Results.Content(DevLoginPage(target, error is not null), "text/html; charset=utf-8");
        });

        if (!options.UseOidc)
        {
            group.MapPost("/login", async (HttpContext context, ILogger<GatewayAuthOptions> logger) =>
            {
                var form = await context.Request.ReadFormAsync();
                var userName = form["username"].ToString().Trim();
                var password = form["password"].ToString();
                var target = SafeReturnUrl(form["returnUrl"]);
                var user = options.DevLogin.Users.FirstOrDefault(u => string.Equals(u.UserName, userName, StringComparison.OrdinalIgnoreCase));
                if (user is null || string.IsNullOrEmpty(user.Password) || !FixedTimeEquals(user.Password, password))
                {
                    logger.LogWarning("Failed dev login for {User} from {Remote}", userName, context.Connection.RemoteIpAddress);
                    return Results.Redirect($"/auth/login?error=1&returnUrl={Uri.EscapeDataString(target)}");
                }
                var identity = new ClaimsIdentity(
                [
                    new Claim(ServiceClaims.Subject, "dev:" + user.UserName.ToLowerInvariant()),
                    new Claim(ServiceClaims.Name, user.DisplayName ?? user.UserName),
                    .. string.IsNullOrWhiteSpace(user.Email) ? Array.Empty<Claim>() : [new Claim(ServiceClaims.Email, user.Email)]
                ], CookieAuthenticationDefaults.AuthenticationScheme, ServiceClaims.Name, "role");
                await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
                logger.LogInformation("Dev login for {User}", user.UserName);
                return Results.Redirect(target);
            }).DisableAntiforgery();
        }

        group.MapPost("/logout", async (HttpContext context) =>
        {
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            if (options.UseOidc)
                return Results.SignOut(new AuthenticationProperties { RedirectUri = "/" }, [OpenIdConnectDefaults.AuthenticationScheme]);
            return Results.Redirect("/auth/login");
        }).DisableAntiforgery();

        group.MapGet("/me", (HttpContext context) =>
            UserIdentity.From(context.User) is { } u ? Results.Ok(new { id = u.Id, name = u.Name, email = u.Email }) : Results.Unauthorized());
    }

    /// <summary>Only local paths are allowed as post-login redirects (no open redirect).</summary>
    public static string SafeReturnUrl(string? returnUrl) =>
        !string.IsNullOrEmpty(returnUrl) && returnUrl.StartsWith('/') && !returnUrl.StartsWith("//") && !returnUrl.StartsWith("/\\")
            ? returnUrl : "/";

    private static bool FixedTimeEquals(string expected, string actual) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(expected)), SHA256.HashData(Encoding.UTF8.GetBytes(actual)));

    private static string DevLoginPage(string returnUrl, bool failed) => $$"""
        <!doctype html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Sign in · LawHive</title><link rel="stylesheet" href="/app.css"></head>
        <body class="login-page">
          <form class="login-card" method="post" action="/auth/login">
            <h1>⚖ LawHive</h1>
            <p class="muted">Development sign-in. Configure OIDC (Authentication:Oidc) for real deployments.</p>
            {{(failed ? "<p class=\"login-error\">Unknown user or wrong password.</p>" : "")}}
            <input type="hidden" name="returnUrl" value="{{WebUtility.HtmlEncode(returnUrl)}}">
            <label>Username <input class="input" name="username" autocomplete="username" required autofocus></label>
            <label>Password <input class="input" name="password" type="password" autocomplete="current-password" required></label>
            <button class="btn primary" type="submit">Sign in</button>
          </form>
        </body></html>
        """;
}
