using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.IdentityModel.Tokens;
using Stock.Infrastructure.Tests.Integration;

namespace Stock.Api.Tests;

/// <summary>The whole service over HTTP (real Program, middleware, JWT, migrations at
/// startup) against a disposable PostgreSQL database. Skipped without TEST_DATABASE_URL.</summary>
[Trait("Category", "Integration")]
public sealed class ApiIntegrationTests : IClassFixture<TestDatabase>, IAsyncLifetime
{
    private const string JwtSecret = "integration-test-secret-0123456789-abcdef";
    private const string ServiceKey = "integration-test-service-key";

    private readonly TestDatabase _database;
    private readonly Dictionary<string, string?> _previousEnv = [];
    private WebApplicationFactory<Program>? _factory;

    public ApiIntegrationTests(TestDatabase database) => _database = database;

    public Task InitializeAsync()
    {
        if (TestDatabase.ServerConnectionString is null)
        {
            return Task.CompletedTask;
        }

        // Program reads its configuration from the environment at startup.
        SetEnv("ConnectionStrings__StockDb", _database.ConnectionString);
        SetEnv("JWT_SECRET", JwtSecret);
        SetEnv("SERVICE_API_KEY", ServiceKey);
        SetEnv("MENU_SERVICE_URL", "http://127.0.0.1:1"); // nothing listens: menu-service is "down"
        _factory = new WebApplicationFactory<Program>();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        foreach (var (name, value) in _previousEnv)
        {
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    private void SetEnv(string name, string value)
    {
        _previousEnv[name] = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
    }

    private static string Token(Guid tenant, string role = "manager")
    {
        var credentials = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtSecret)), SecurityAlgorithms.HmacSha256);
        var jwt = new JwtSecurityToken(
            "goodfood-auth", "goodfood-api",
            [new Claim("sub", "it-user"), new Claim("tenant_id", tenant.ToString()), new Claim("role_slugs", role), new Claim("typ", "access")],
            expires: DateTime.UtcNow.AddMinutes(10), signingCredentials: credentials);
        return new JwtSecurityTokenHandler().WriteToken(jwt);
    }

    private HttpClient UserClient(Guid tenant)
    {
        var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(tenant));
        return client;
    }

    private HttpClient InternalClient()
    {
        var client = _factory!.CreateClient();
        client.DefaultRequestHeaders.Add("X-Service-Key", ServiceKey);
        return client;
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>());

    [IntegrationFact]
    public async Task Service_starts_migrates_and_reports_ready()
    {
        using var client = _factory!.CreateClient();

        (await client.GetAsync("/healthz")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/readyz")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync("/api/stocks")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [IntegrationFact]
    public async Task The_openapi_document_is_generated_for_every_route()
    {
        using var client = _factory!.CreateClient();

        var response = await client.GetAsync("/docs/v1/openapi.json");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var document = await JsonAsync(response);
        var paths = document.GetProperty("paths").EnumerateObject().Select(p => p.Name).ToList();
        paths.Should().Contain("/api/stocks").And.Contain("/api/replenishment-requests");
        document.GetProperty("components").GetProperty("securitySchemes").TryGetProperty("Bearer", out _).Should().BeTrue();
    }

    [IntegrationFact]
    public async Task Manager_stock_lifecycle_with_movements_and_conflicts()
    {
        var tenant = Guid.NewGuid();
        using var client = UserClient(tenant);

        var created = await client.PostAsJsonAsync("/api/stocks",
            new { name = "Tomatoes", unit = "kg", quantityOnHand = 10, thresholdMin = 4, thresholdMax = 20 });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await JsonAsync(created)).GetProperty("id").GetGuid();

        (await client.PostAsJsonAsync("/api/stocks",
            new { name = "Tomatoes", unit = "kg", quantityOnHand = 1, thresholdMin = 0, thresholdMax = 5 }))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);

        var out1 = await client.PostAsJsonAsync($"/api/stocks/{id}/movements", new { type = "OUT", quantity = 7, reason = "service" });
        out1.StatusCode.Should().Be(HttpStatusCode.Created);
        (await JsonAsync(out1)).GetProperty("autoReplenishment").GetProperty("quantityRequested").GetDecimal().Should().Be(17);

        (await client.PostAsJsonAsync($"/api/stocks/{id}/movements", new { type = "OUT", quantity = 50, reason = "too much" }))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);

        var detail = await JsonAsync(await client.GetAsync($"/api/stocks/{id}"));
        detail.GetProperty("item").GetProperty("quantityOnHand").GetDecimal().Should().Be(3);
        detail.GetProperty("movements").GetArrayLength().Should().Be(1);

        // Deleting needs the menu-service recipe check: unreachable here, so it fails closed (503).
        (await client.DeleteAsync($"/api/stocks/{id}")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        // Another tenant cannot see the item.
        using var stranger = UserClient(Guid.NewGuid());
        (await stranger.GetAsync($"/api/stocks/{id}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [IntegrationFact]
    public async Task Internal_order_endpoints_consume_with_shortfall_and_restore()
    {
        var tenant = Guid.NewGuid();
        using var manager = UserClient(tenant);
        var created = await manager.PostAsJsonAsync("/api/stocks",
            new { name = "Cheese", unit = "kg", quantityOnHand = 4, thresholdMin = 1, thresholdMax = 10 });
        var itemId = (await JsonAsync(created)).GetProperty("id").GetGuid();
        var orderId = Guid.NewGuid();
        var lines = new[] { new { stockItemId = itemId, quantity = 10 } };

        using var unauthenticated = _factory!.CreateClient();
        (await unauthenticated.PostAsJsonAsync("/internal/stocks/consume", new { orderId, tenantId = tenant, lines }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var internalClient = InternalClient();
        var check = await JsonAsync(await internalClient.PostAsJsonAsync("/internal/stocks/check", new { tenantId = tenant, lines }));
        check.GetProperty("available").GetBoolean().Should().BeFalse();
        check.GetProperty("missing")[0].GetProperty("onHand").GetDecimal().Should().Be(4);

        var consume = await JsonAsync(await internalClient.PostAsJsonAsync("/internal/stocks/consume", new { orderId, tenantId = tenant, lines }));
        consume.GetProperty("status").GetString().Should().Be("APPLIED");
        consume.GetProperty("shortfalls")[0].GetProperty("shortfall").GetDecimal().Should().Be(6);

        (await JsonAsync(await internalClient.PostAsJsonAsync("/internal/stocks/consume", new { orderId, tenantId = tenant, lines })))
            .GetProperty("status").GetString().Should().Be("ALREADY_APPLIED");

        var detail = await JsonAsync(await manager.GetAsync($"/api/stocks/{itemId}"));
        detail.GetProperty("item").GetProperty("quantityOnHand").GetDecimal().Should().Be(0);
        detail.GetProperty("movements")[0].GetProperty("shortfall").GetDecimal().Should().Be(6);

        (await JsonAsync(await internalClient.PostAsJsonAsync("/internal/stocks/restore", new { orderId, tenantId = tenant })))
            .GetProperty("status").GetString().Should().Be("RESTORED");
        (await JsonAsync(await manager.GetAsync($"/api/stocks/{itemId}")))
            .GetProperty("item").GetProperty("quantityOnHand").GetDecimal().Should().Be(4);
    }
}
