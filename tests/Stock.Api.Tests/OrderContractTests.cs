using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Stock.Api.Controllers;
using Stock.Api.Middleware;
using Stock.Application;
using Stock.Domain.Entities;
using Stock.Domain.Repositories;

namespace Stock.Api.Tests;

/// <summary>
/// Provider side of the order-service -> stock-service contract.
///
/// Contracts/order-stock.contract.json is a copy of contracts/order-stock/ at the root of
/// the workspace; order-service plays the same file against its client
/// (internal/adapter/stockclient/contract_test.go). Here each request of the contract is
/// replayed against the real controller, MediatR handlers, validators and error middleware
/// (in-memory repositories instead of PostgreSQL), and the response must keep the status, every
/// field of the contract with its JSON type, and the exact value of the fields listed in "exact"
/// (statuses order-service branches on). Extra fields are allowed.
/// </summary>
public sealed class OrderContractTests
{
    private const string ServiceKey = "contract-service-key";

    private static readonly string[] KnownStates =
    [
        "the restaurant has 10 kg of the stock item",
        "the order already consumed the stock item",
        "the order was cancelled before consuming",
        "any",
    ];

    private static JsonObject LoadContract() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Contracts", "order-stock.contract.json")))!.AsObject();

    [Fact]
    public async Task Every_interaction_of_the_contract_holds()
    {
        var contract = LoadContract();
        var ids = contract["ids"]!.AsObject();
        var failures = new List<string>();

        foreach (var interaction in contract["interactions"]!.AsArray().Select(i => i!.AsObject()))
        {
            var name = interaction["name"]!.GetValue<string>();
            var state = interaction["state"]!.GetValue<string>();
            Assert.Contains(state, KnownStates); // a new state needs a fixture in Seed()

            using var host = await StartProviderAsync(state, ids);
            var client = host.GetTestClient();

            var request = interaction["request"]!.AsObject();
            var message = new HttpRequestMessage(new HttpMethod(request["method"]!.GetValue<string>()), request["path"]!.GetValue<string>());
            if (request["headers"] is JsonObject headers)
            {
                foreach (var (key, value) in headers)
                {
                    message.Headers.TryAddWithoutValidation(key, value!.GetValue<string>().Replace("${SERVICE_KEY}", ServiceKey));
                }
            }

            if (request["body"] is { } body)
            {
                message.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            }

            var response = await client.SendAsync(message);
            var text = await response.Content.ReadAsStringAsync();

            var expected = interaction["response"]!.AsObject();
            var expectedStatus = expected["status"]!.GetValue<int>();
            if ((int)response.StatusCode != expectedStatus)
            {
                failures.Add($"[{name}] status {(int)response.StatusCode}, contract says {expectedStatus}; body: {text}");
                continue;
            }

            JsonNode? got;
            try
            {
                got = JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                failures.Add($"[{name}] response is not JSON: {text}");
                continue;
            }

            var exact = expected["exact"]?.AsArray().Select(p => p!.GetValue<string>()) ?? [];
            var problems = ShapeProblems("$", expected["body"], got).Concat(ExactProblems(exact, expected["body"], got)).ToList();
            if (problems.Count > 0)
            {
                failures.Add($"[{name}] {string.Join("; ", problems)}; body: {text}");
            }
        }

        Assert.True(failures.Count == 0, "The response breaks the contract:\n" + string.Join("\n", failures));
    }

    // The checkers themselves must catch a broken response, or the contract proves nothing.
    [Fact]
    public void Checkers_detect_breaking_changes()
    {
        var want = JsonNode.Parse("""{"status":"APPLIED","shortfalls":[{"stockItemId":"x","shortfall":40}]}""");

        Assert.Contains("$.status: missing", ShapeProblems("$", want, JsonNode.Parse("""{"state":"APPLIED","shortfalls":[]}""")));
        Assert.Contains(ShapeProblems("$", want, JsonNode.Parse("""{"status":"APPLIED","shortfalls":[{"stockItemId":"x","shortfall":"40"}]}""")),
            p => p.StartsWith("$.shortfalls[0].shortfall: expected number"));
        Assert.Contains(ShapeProblems("$", want, JsonNode.Parse("""{"status":"APPLIED","shortfalls":{}}""")),
            p => p.Contains("expected an array"));
        Assert.Contains(ExactProblems(["$.status"], want, JsonNode.Parse("""{"status":"Applied","shortfalls":[]}""")),
            p => p.Contains("expected APPLIED, got Applied"));

        var withExtras = JsonNode.Parse("""{"status":"APPLIED","shortfalls":[{"stockItemId":"x","shortfall":1,"name":"extra"}],"more":true}""");
        Assert.Empty(ShapeProblems("$", want, withExtras));
        Assert.Empty(ExactProblems(["$.status"], want, withExtras));
    }

    // ── Provider under test: real HTTP pipeline, in-memory persistence ──────────────

    private static async Task<IHost> StartProviderAsync(string state, JsonObject ids)
    {
        var data = Seed(state, ids);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration["SERVICE_API_KEY"] = ServiceKey;
        builder.Logging.ClearProviders();

        builder.Services.AddApplication();
        builder.Services.AddControllers().AddApplicationPart(typeof(InternalStocksController).Assembly);
        builder.Services.AddSingleton<IStockItemRepository>(data.Stocks);
        builder.Services.AddSingleton<IReplenishmentRequestRepository>(new FakeReplenishments());
        builder.Services.AddSingleton<IOrderConsumptionRepository>(data.Consumptions);
        builder.Services.AddSingleton<IUnitOfWork>(new FakeUnitOfWork());

        var app = builder.Build();
        app.UseMiddleware<RequestIdMiddleware>();
        app.UseMiddleware<ExceptionHandlingMiddleware>();
        app.MapControllers();
        await app.StartAsync();
        return app;
    }

    private sealed record ProviderData(FakeStocks Stocks, FakeConsumptions Consumptions);

    private static ProviderData Seed(string state, JsonObject ids)
    {
        var restaurant = Guid.Parse(ids["restaurant"]!.GetValue<string>());
        var stockItemId = Guid.Parse(ids["stockItem"]!.GetValue<string>());

        var item = new StockItem(restaurant, "Steak", "kg", 10m, 2m, 20m);
        typeof(StockItem).GetProperty(nameof(StockItem.Id))!.SetValue(item, stockItemId);

        var stocks = new FakeStocks();
        var consumptions = new FakeConsumptions();
        stocks.Add(item);

        switch (state)
        {
            case "the restaurant has 10 kg of the stock item":
            case "any":
                break;
            case "the order already consumed the stock item":
                consumptions.Add(OrderConsumption.Applied(
                    Guid.Parse(ids["orderConsumed"]!.GetValue<string>()), restaurant, [new ConsumptionLine(stockItemId, 2.5m)]));
                break;
            case "the order was cancelled before consuming":
                consumptions.Add(OrderConsumption.CancelledBeforeConsume(
                    Guid.Parse(ids["orderCancelled"]!.GetValue<string>()), restaurant));
                break;
            default:
                throw new InvalidOperationException($"Unknown provider state '{state}': add it to KnownStates and Seed().");
        }

        return new ProviderData(stocks, consumptions);
    }

    // ── Response checks ─────────────────────────────────────────────────────────────

    /// <summary>What <paramref name="got"/> lacks compared to <paramref name="want"/>: a missing key or a
    /// value of another JSON type. Arrays are compared element by element against the first example;
    /// extra keys are ignored.</summary>
    internal static List<string> ShapeProblems(string path, JsonNode? want, JsonNode? got)
    {
        var problems = new List<string>();
        switch (want)
        {
            case JsonObject w:
                if (got is not JsonObject g)
                {
                    problems.Add($"{path}: expected an object, got {KindOf(got)}");
                    break;
                }

                foreach (var (key, value) in w.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    if (!g.ContainsKey(key))
                    {
                        problems.Add($"{path}.{key}: missing");
                        continue;
                    }

                    problems.AddRange(ShapeProblems($"{path}.{key}", value, g[key]));
                }

                break;

            case JsonArray wa:
                if (got is not JsonArray ga)
                {
                    problems.Add($"{path}: expected an array, got {KindOf(got)}");
                    break;
                }

                if (wa.Count == 0)
                {
                    break;
                }

                if (ga.Count == 0)
                {
                    problems.Add($"{path}: empty array, the contract expects at least one element");
                    break;
                }

                for (var i = 0; i < ga.Count; i++)
                {
                    problems.AddRange(ShapeProblems($"{path}[{i}]", wa[0], ga[i]));
                }

                break;

            default:
                if (KindOf(want) != KindOf(got))
                {
                    problems.Add($"{path}: expected {KindOf(want)}, got {KindOf(got)}");
                }

                break;
        }

        return problems;
    }

    /// <summary>Fields listed in "exact" (paths like "$.status") must have the contract's value, not only its type.
    /// A field present with the value null is not the same as a missing field.</summary>
    internal static List<string> ExactProblems(IEnumerable<string> paths, JsonNode? want, JsonNode? got)
    {
        var problems = new List<string>();
        foreach (var path in paths)
        {
            var (expectedFound, expected) = Lookup(want, path);
            var (actualFound, actual) = Lookup(got, path);
            if (!expectedFound)
            {
                problems.Add($"{path}: listed as exact but absent from the contract body");
            }
            else if (!actualFound)
            {
                problems.Add($"{path}: missing");
            }
            else if (!JsonNode.DeepEquals(expected, actual))
            {
                problems.Add($"{path}: expected {expected?.ToJsonString() ?? "null"}, got {actual?.ToJsonString() ?? "null"}".Replace("\"", string.Empty));
            }
        }

        return problems;
    }

    private static (bool Found, JsonNode? Value) Lookup(JsonNode? node, string path)
    {
        foreach (var key in path.Replace("$.", string.Empty).Split('.'))
        {
            if (node is not JsonObject o || !o.TryGetPropertyValue(key, out var next))
            {
                return (false, null);
            }

            node = next;
        }

        return (true, node);
    }

    private static string KindOf(JsonNode? node) => node switch
    {
        null => "null",
        JsonObject => "object",
        JsonArray => "array",
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.True or JsonValueKind.False => "boolean",
            JsonValueKind.Number => "number",
            JsonValueKind.String => "string",
            _ => "null",
        },
        _ => "unknown",
    };

    // ── In-memory persistence: only what the internal endpoints touch ───────────────

    private sealed class FakeStocks : IStockItemRepository
    {
        private readonly Dictionary<Guid, StockItem> items = [];

        public void Add(StockItem item) => items[item.Id] = item;

        public Task<IReadOnlyList<StockItem>> GetByIdsAsync(IEnumerable<Guid> ids, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<StockItem>>(ids.Where(items.ContainsKey).Select(id => items[id]).ToList());

        public Task AddMovementAsync(StockMovement movement, CancellationToken ct = default) => Task.CompletedTask;

        public Task<StockItem?> GetByIdAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<StockItem>> ListByTenantAsync(Guid tenantId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task AddAsync(StockItem item, CancellationToken ct = default) => throw new NotSupportedException();

        public void Remove(StockItem item) => throw new NotSupportedException();

        public Task<bool> NameExistsAsync(Guid tenantId, string name, Guid excludingId, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeConsumptions : IOrderConsumptionRepository
    {
        private readonly Dictionary<Guid, OrderConsumption> byOrder = [];

        public void Add(OrderConsumption consumption) => byOrder[consumption.OrderId] = consumption;

        public Task<OrderConsumption?> GetByOrderIdAsync(Guid orderId, CancellationToken ct = default) =>
            Task.FromResult(byOrder.GetValueOrDefault(orderId));

        public Task AddAsync(OrderConsumption consumption, CancellationToken ct = default)
        {
            Add(consumption);
            return Task.CompletedTask;
        }

        public Task<bool> AnyForStockItemAsync(Guid stockItemId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeReplenishments : IReplenishmentRequestRepository
    {
        public Task<bool> HasPendingForItemAsync(Guid stockItemId, CancellationToken ct = default) => Task.FromResult(false);

        public Task AddAsync(ReplenishmentRequest request, CancellationToken ct = default) => Task.CompletedTask;

        public Task<ReplenishmentRequest?> GetByIdAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<ReplenishmentRequest>> ListByTenantAsync(Guid tenantId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<ReplenishmentRequest>> ListAllAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<bool> AnyForItemAsync(Guid stockItemId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeUnitOfWork : IUnitOfWork
    {
        public Task SaveChangesAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
}
