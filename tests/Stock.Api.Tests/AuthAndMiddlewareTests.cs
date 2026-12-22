using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Stock.Api.Auth;
using Stock.Api.Middleware;
using Stock.Domain.Errors;
using ServiceKeyAttribute = Stock.Api.Auth.ServiceKeyAttribute;

namespace Stock.Api.Tests;

public class AuthAndMiddlewareTests
{
    private static ClaimsPrincipal Principal(params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), "test"));

    [Fact]
    public void Current_user_is_built_from_jwt_claims()
    {
        var tenant = Guid.NewGuid();

        var user = CurrentUserFactory.FromClaims(Principal(
            ("sub", "user-1"), ("tenant_id", tenant.ToString()), ("role_slugs", "Manager"), ("role_slugs", "manager"), ("role_slugs", "ADMIN")));

        user.UserId.Should().Be("user-1");
        user.TenantId.Should().Be(tenant);
        user.Roles.Should().BeEquivalentTo("manager", "admin");
    }

    [Fact]
    public void Current_user_falls_back_to_name_identifier_and_tolerates_missing_claims()
    {
        var user = CurrentUserFactory.FromClaims(Principal((ClaimTypes.NameIdentifier, "nid"), ("tenant_id", "not-a-guid")));

        user.UserId.Should().Be("nid");
        user.TenantId.Should().BeNull();
        user.Roles.Should().BeEmpty();

        CurrentUserFactory.FromClaims(Principal()).UserId.Should().BeEmpty();
    }

    private static AuthorizationFilterContext FilterContext(string? expectedKey, string? providedKey)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["SERVICE_API_KEY"] = expectedKey })
            .Build();
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton<IConfiguration>(config).BuildServiceProvider(),
        };
        if (providedKey is not null)
        {
            http.Request.Headers[ServiceKeyAttribute.HeaderName] = providedKey;
        }

        return new AuthorizationFilterContext(new ActionContext(http, new RouteData(), new ActionDescriptor()), []);
    }

    [Fact]
    public void Matching_service_key_is_accepted()
    {
        var ctx = FilterContext("secret", "secret");
        new ServiceKeyAttribute().OnAuthorization(ctx);
        ctx.Result.Should().BeNull();
    }

    [Theory]
    [InlineData("secret", "wrong")]
    [InlineData("secret", null)]
    [InlineData("secret", "")]
    [InlineData(null, "secret")]
    [InlineData("", "")]
    public void Wrong_missing_or_unconfigured_service_key_is_unauthorized(string? expected, string? provided)
    {
        var ctx = FilterContext(expected, provided);
        new ServiceKeyAttribute().OnAuthorization(ctx);
        ctx.Result.Should().BeOfType<UnauthorizedObjectResult>();
    }

    private static async Task<(DefaultHttpContext Ctx, string Body)> RunAsync(RequestDelegate next, string? requestId = "rid-1")
    {
        var ctx = new DefaultHttpContext();
        ctx.Response.Body = new MemoryStream();
        if (requestId is not null)
        {
            ctx.Response.Headers["X-Request-ID"] = requestId;
        }

        await new ExceptionHandlingMiddleware(next, NullLogger<ExceptionHandlingMiddleware>.Instance).InvokeAsync(ctx);
        ctx.Response.Body.Position = 0;
        return (ctx, await new StreamReader(ctx.Response.Body).ReadToEndAsync());
    }

    [Fact]
    public async Task Success_passes_through()
    {
        var (ctx, body) = await RunAsync(_ => Task.CompletedTask);
        ctx.Response.StatusCode.Should().Be(200);
        body.Should().BeEmpty();
    }

    [Theory]
    [InlineData(DomainErrorCode.Validation, 400)]
    [InlineData(DomainErrorCode.NotFound, 404)]
    [InlineData(DomainErrorCode.Forbidden, 403)]
    [InlineData(DomainErrorCode.Conflict, 409)]
    [InlineData(DomainErrorCode.InvalidTransition, 409)]
    [InlineData(DomainErrorCode.Unavailable, 503)]
    [InlineData((DomainErrorCode)99, 500)]
    public async Task Domain_errors_map_to_http_statuses(DomainErrorCode code, int status)
    {
        var (ctx, body) = await RunAsync(_ => throw new DomainException(code, "explained"));

        ctx.Response.StatusCode.Should().Be(status);
        body.Should().Contain("explained").And.Contain("rid-1");
    }

    [Fact]
    public async Task Unexpected_errors_are_hidden_behind_a_500()
    {
        var (ctx, body) = await RunAsync(_ => throw new InvalidOperationException("secret detail"));

        ctx.Response.StatusCode.Should().Be(500);
        body.Should().Contain("Internal server error").And.NotContain("secret detail");
    }

    [Fact]
    public async Task Request_id_is_propagated_or_generated()
    {
        var next = new RequestDelegate(_ => Task.CompletedTask);

        var given = new DefaultHttpContext();
        given.Request.Headers["X-Request-ID"] = "abc";
        await new RequestIdMiddleware(next).InvokeAsync(given);
        given.Response.Headers["X-Request-ID"].ToString().Should().Be("abc");

        var generated = new DefaultHttpContext();
        await new RequestIdMiddleware(next).InvokeAsync(generated);
        Guid.TryParse(generated.Response.Headers["X-Request-ID"].ToString(), out _).Should().BeTrue();
    }
}
