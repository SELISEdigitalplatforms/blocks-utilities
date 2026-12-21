using System.Net;
using System.Reflection;
using Api.Controllers;
using Blocks.Genesis;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;

namespace XUnitTest.Api;

/// <summary>
/// Genesis' root tenant guard refuses a token of the root tenant (a console user's own sign-in or a root client
/// credential, not an impersonation) on every endpoint that is not marked <see cref="RootConsoleApiAttribute"/>.
/// Utilities marks none: its console reaches every page inside a project, with the token impersonated into it (root
/// data by impersonating into the root project), and its machine callers use project or billing tenant credentials.
/// </summary>
public sealed class RootTenantGuardAdoptionTests : IAsyncDisposable
{
    private const string RootTenant = "root-tenant";
    private const string ProjectTenant = "project-tenant";

    private WebApplication? _app;

    public async ValueTask DisposeAsync()
    {
        BlocksContext.SetContext(null);
        if (_app != null)
        {
            await _app.DisposeAsync();
        }
    }

    [Fact]
    public void No_endpoint_carries_RootConsoleApi()
    {
        var controllers = typeof(SubscriptionPlansController).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
            .ToList();

        controllers.Should().NotBeEmpty();
        controllers.Where(c => c.GetCustomAttribute<RootConsoleApiAttribute>() != null).Should().BeEmpty();
        controllers
            .SelectMany(c => c.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => m.GetCustomAttribute<RootConsoleApiAttribute>() != null)
                .Select(m => $"{c.Name}.{m.Name}"))
            .Should().BeEmpty("no Utilities endpoint is called with a plain root token");
    }

    [Theory]
    [InlineData("GET", "/subscription-plans")]
    [InlineData("GET", "/meter-catalogue")]
    [InlineData("GET", "/subscription-background-work/dead-letters")]
    [InlineData("GET", "/drive/connections/me")]
    public async Task Root_tenant_data_refuses_the_console_users_own_root_token(string method, string path)
    {
        var client = await StartAsync(PlainRoot());

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Root_Tenant_Token_Not_Allowed");
    }

    [Fact]
    public async Task Root_tenant_data_refuses_a_root_client_credential()
    {
        var client = await StartAsync(Context(RootTenant, RootTenant, userId: null, impersonated: false, clientId: "client-1"));

        var response = await client.GetAsync("/subscription-plans");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task The_root_project_reached_by_impersonation_is_untouched()
    {
        // Platform admins reach root plans, meters and credit offers by impersonating into the root project.
        var client = await StartAsync(Context(RootTenant, RootTenant, userId: "u-1", impersonated: true));

        var response = await client.GetAsync("/subscription-plans");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_project_reached_by_impersonation_is_untouched()
    {
        // The console sends the root key as the request tenant inside a project too; the token is the project's.
        var client = await StartAsync(Context(ProjectTenant, RootTenant, userId: "u-1", impersonated: true));

        var response = await client.GetAsync("/subscription-plans");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_project_tenants_own_client_credential_is_untouched()
    {
        var client = await StartAsync(Context(ProjectTenant, ProjectTenant, userId: null, impersonated: false, clientId: "client-1"));

        var response = await client.GetAsync("/subscription-plans");

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Anonymous_webhooks_are_skipped()
    {
        var client = await StartAsync(PlainRoot());

        var response = await client.PostAsync("/payments/adyen/webhooks/standard", content: null);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    // ---------- host: Utilities' routes, the real guard in Enforce, and no endpoint execution ----------

    private async Task<HttpClient> StartAsync(BlocksContext caller)
    {
        var tenants = new Mock<ITenants>();
        tenants.Setup(t => t.GetTenantByID(RootTenant)).Returns(TenantOf(RootTenant, isRoot: true));
        tenants.Setup(t => t.GetTenantByID(ProjectTenant)).Returns(TenantOf(ProjectTenant, isRoot: false));

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddControllers().AddApplicationPart(typeof(SubscriptionPlansController).Assembly);
        builder.Services.AddSingleton(tenants.Object);
        builder.Services.AddSingleton(new RootTenantGuardSettings(RootTenantGuardMode.Enforce, "test"));

        _app = builder.Build();
        _app.UseRouting();
        // What Genesis does for a real token: the caller's BlocksContext for the rest of the request.
        _app.Use(async (_, next) =>
        {
            BlocksContext.SetContext(caller);
            await next();
        });
        _app.UseRootTenantGuard();
        // The guard let the request through: answer here so no controller (and none of its services) runs.
        _app.Use((HttpContext context, RequestDelegate _) =>
        {
            context.Response.StatusCode = context.GetEndpoint() == null ? StatusCodes.Status404NotFound : StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });
        _app.MapControllers();
        await _app.StartAsync();
        return _app.GetTestClient();
    }

    private static Tenant TenantOf(string tenantId, bool isRoot) => new()
    {
        TenantId = tenantId,
        IsRootTenant = isRoot,
        DbConnectionString = string.Empty,
        JwtTokenParameters = new JwtTokenParameters { PrivateCertificatePassword = string.Empty, IssueDate = DateTime.UtcNow },
    };

    private static BlocksContext PlainRoot() => Context(RootTenant, RootTenant, userId: "u-1", impersonated: false);

    private static BlocksContext Context(string tenantId, string requestTenantId, string? userId, bool impersonated, string? clientId = null) =>
        BlocksContext.Create(
            tenantId: tenantId, roles: null, userId: userId, isAuthenticated: true,
            requestUri: "https://test", organizationId: "default", expireOn: DateTime.UtcNow.AddHours(1),
            email: null, permissions: null, userName: null, phoneNumber: null, displayName: null,
            oauthToken: null, originalTenantId: requestTenantId, applicationDomain: "test",
            impersonated: impersonated, clientId: clientId);
}
