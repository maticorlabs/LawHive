using System.Net;
using LawHive.Gateway;
using LawHive.Tests.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace LawHive.Gateway.Tests;

/// <summary>A stand-in Documents service that echoes what the gateway forwarded.</summary>
public sealed class EchoBackend : IAsyncDisposable
{
    private readonly WebApplication _app;
    public string Url { get; }

    public EchoBackend()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        _app.Run(async ctx =>
        {
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsJsonAsync(new
            {
                path = ctx.Request.Path.Value,
                authorization = ctx.Request.Headers.Authorization.ToString(),
                cookie = ctx.Request.Headers.Cookie.ToString()
            });
        });
        _app.StartAsync().GetAwaiter().GetResult();
        Url = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}

public sealed class GatewayFactory : WebApplicationFactory<Program>
{
    public EchoBackend Backend { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production"); // dev login must come from explicit configuration, not appsettings.Development.json
        builder.UseSetting("ServiceAuth:SigningKey", TestAuth.SigningKey);
        builder.UseSetting("Authentication:DevLogin:Enabled", "true");
        builder.UseSetting("Authentication:DevLogin:Users:0:UserName", "alice");
        builder.UseSetting("Authentication:DevLogin:Users:0:DisplayName", "Alice Advocate");
        builder.UseSetting("Authentication:DevLogin:Users:0:Password", "correct horse");
        builder.UseSetting("ReverseProxy:Clusters:documents:Destinations:primary:Address", Backend.Url + "/");
    }

    public HttpClient Browser() => CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

    public async Task<HttpClient> SignedIn()
    {
        var client = Browser();
        var login = await client.PostAsync("/auth/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["username"] = "alice", ["password"] = "correct horse", ["returnUrl"] = "/"
        }));
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.Equal("/", login.Headers.Location!.OriginalString);
        return client;
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await Backend.DisposeAsync();
    }
}

public class GatewayAuthTests(GatewayFactory factory) : IClassFixture<GatewayFactory>
{
    [Fact]
    public async Task AnonymousApiCallsGet401AndPagesRedirectToLogin()
    {
        var client = factory.Browser();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/cases")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/system/health")).StatusCode);

        var page = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, page.StatusCode);
        Assert.StartsWith("/auth/login?returnUrl=", page.Headers.Location!.OriginalString);

        var login = await client.GetAsync("/auth/login");
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Contains("<form", await login.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task WrongPasswordDoesNotSignIn()
    {
        var client = factory.Browser();
        var login = await client.PostAsync("/auth/login", new FormUrlEncodedContent(new Dictionary<string, string> { ["username"] = "alice", ["password"] = "wrong" }));
        Assert.Contains("error=1", login.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/cases")).StatusCode);
    }

    [Fact]
    public async Task SignedInRequestsAreProxiedWithAServiceTokenAndWithoutTheCookie()
    {
        var client = await factory.SignedIn();
        var echo = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync("/api/cases")).RootElement;

        Assert.Equal("/api/cases", echo.GetProperty("path").GetString());
        Assert.Equal("", echo.GetProperty("cookie").GetString());
        var auth = echo.GetProperty("authorization").GetString()!;
        Assert.StartsWith("Bearer ", auth);
        var principal = TestAuth.Tokens().Validate(auth["Bearer ".Length..], out var failure);
        Assert.Null(failure);
        Assert.Equal("dev:alice", principal!.FindFirst("sub")!.Value);
        Assert.Equal("gateway", principal.FindFirst("svc")!.Value);

        var me = await client.GetStringAsync("/auth/me");
        Assert.Contains("Alice Advocate", me);
    }

    [Fact]
    public async Task ClientSuppliedAuthorizationHeaderIsReplaced()
    {
        var client = await factory.SignedIn();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/cases");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + TestAuth.Token("agents", "dev:root"));
        var echo = System.Text.Json.JsonDocument.Parse(await (await client.SendAsync(request)).Content.ReadAsStringAsync()).RootElement;
        var principal = TestAuth.Tokens().Validate(echo.GetProperty("authorization").GetString()!["Bearer ".Length..], out _);
        Assert.Equal("dev:alice", principal!.FindFirst("sub")!.Value);
        Assert.Equal("gateway", principal.FindFirst("svc")!.Value);
    }

    [Fact]
    public async Task StateChangingApiCallsNeedTheCsrfHeader()
    {
        var client = await factory.SignedIn();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/api/cases", new StringContent("{}"))).StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/cases") { Content = new StringContent("{}") };
        request.Headers.Add(GatewayAuth.CsrfHeader, "1");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task LogoutEndsTheSession()
    {
        var client = await factory.SignedIn();
        await client.PostAsync("/auth/logout", null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/cases")).StatusCode);
    }

    [Theory]
    [InlineData("/cases/1", "/cases/1")]
    [InlineData("https://evil.example/", "/")]
    [InlineData("//evil.example/", "/")]
    [InlineData("/\\evil.example", "/")]
    [InlineData(null, "/")]
    public void ReturnUrlsAreLocalOnly(string? input, string expected) => Assert.Equal(expected, GatewayAuth.SafeReturnUrl(input));
}

public class GatewayStartupTests
{
    [Fact]
    public void GatewayRefusesToStartWithoutALoginMethod()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Production");
            b.UseSetting("ServiceAuth:SigningKey", TestAuth.SigningKey);
        });
        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("No login method configured", ex.ToString());
    }
}
