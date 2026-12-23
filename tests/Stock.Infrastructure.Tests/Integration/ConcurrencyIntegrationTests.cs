using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Stock.Application.Common;
using Stock.Application.Orders;
using Stock.Application.Stocks;
using Stock.Domain.Entities;
using Stock.Domain.Errors;
using Stock.Infrastructure.Persistence;

namespace Stock.Infrastructure.Tests.Integration;

/// <summary>What the EF InMemory provider cannot show: real transactions, the xmin
/// concurrency token and unique-key races.</summary>
[Trait("Category", "Integration")]
public class ConcurrencyIntegrationTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private const string ConcurrentMessage = "modified concurrently";

    private async Task<StockItem> SeedAsync(Guid tenant, decimal qty, decimal min = 0, decimal max = 100)
    {
        var item = new StockItem(tenant, $"Item {Guid.NewGuid():N}", "kg", qty, min, max);
        await using var db = database.NewContext();
        db.StockItems.Add(item);
        await db.SaveChangesAsync();
        return item;
    }

    private async Task<decimal> QuantityAsync(Guid id)
    {
        await using var db = database.NewContext();
        return (await db.StockItems.AsNoTracking().SingleAsync(i => i.Id == id)).QuantityOnHand;
    }

    /// <summary>Runs <paramref name="count"/> operations at the same instant, each in its own context.</summary>
    private static async Task<List<(bool Ok, Exception? Error)>> RunConcurrentlyAsync(int count, Func<int, Task> operation)
    {
        using var start = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, count).Select(i => Task.Run(async () =>
        {
            start.Wait();
            try
            {
                await operation(i);
                return (true, (Exception?)null);
            }
            catch (Exception ex)
            {
                return (false, ex);
            }
        })).ToList();
        start.Set();
        return [.. await Task.WhenAll(tasks)];
    }

    private static void AssertAllConflicts(IEnumerable<(bool Ok, Exception? Error)> results, string expectedText)
    {
        foreach (var error in results.Where(r => !r.Ok).Select(r => r.Error))
        {
            var domain = error.Should().BeOfType<DomainException>().Subject;
            domain.Code.Should().Be(DomainErrorCode.Conflict);
            domain.Message.Should().Contain(expectedText);
        }
    }

    private async Task<MovementResultDto> MoveAsync(CurrentUser user, Guid itemId, string type, decimal qty)
    {
        await using var db = database.NewContext();
        var handler = new RegisterMovementHandler(
            new StockItemRepository(db), new ReplenishmentRequestRepository(db), new UnitOfWork(db));
        return await handler.Handle(new RegisterMovementCommand(user, itemId, type, qty, "test"), default);
    }

    private async Task<ConsumeResultDto> ConsumeAsync(Guid orderId, Guid tenant, params ConsumptionLine[] lines)
    {
        await using var db = database.NewContext();
        var handler = new ConsumeOrderHandler(
            new StockItemRepository(db), new ReplenishmentRequestRepository(db),
            new OrderConsumptionRepository(db), new UnitOfWork(db));
        return await handler.Handle(new ConsumeOrderCommand(orderId, tenant, lines), default);
    }

    [IntegrationFact]
    public async Task Stale_writer_is_rejected_by_the_xmin_token_and_does_not_overwrite()
    {
        var item = await SeedAsync(Guid.NewGuid(), 10);

        await using var first = database.NewContext();
        await using var second = database.NewContext();
        var a = await new StockItemRepository(first).GetByIdAsync(item.Id);
        var b = await new StockItemRepository(second).GetByIdAsync(item.Id);

        await new StockItemRepository(first).AddMovementAsync(a!.ApplyMovement(MovementType.Out, 8, "A", "u").Movement);
        await new UnitOfWork(first).SaveChangesAsync();

        await new StockItemRepository(second).AddMovementAsync(b!.ApplyMovement(MovementType.Out, 8, "B", "u").Movement);
        var ex = (await ((Func<Task>)(() => new UnitOfWork(second).SaveChangesAsync()))
            .Should().ThrowAsync<DomainException>()).Which;

        ex.Code.Should().Be(DomainErrorCode.Conflict);
        ex.Message.Should().Contain(ConcurrentMessage);
        (await QuantityAsync(item.Id)).Should().Be(2);
        await using var read = database.NewContext();
        (await read.StockMovements.Where(m => m.StockItemId == item.Id).Select(m => m.Reason).ToListAsync())
            .Should().Equal("A"); // the loser's movement was rolled back with its transaction
    }

    [IntegrationFact]
    public async Task Concurrent_out_movements_never_drive_the_stock_below_zero()
    {
        var tenant = Guid.NewGuid();
        var user = new CurrentUser("mgr", tenant, ["manager"]);
        var item = await SeedAsync(tenant, 5);

        var results = await RunConcurrentlyAsync(12, async _ =>
        {
            // A caller retrying on "modified concurrently" until it wins or the stock is insufficient.
            while (true)
            {
                try
                {
                    await MoveAsync(user, item.Id, "OUT", 1);
                    return;
                }
                catch (DomainException ex) when (ex.Message.Contains(ConcurrentMessage))
                {
                    // Lost the race: loop and try again.
                }
            }
        });

        results.Count(r => r.Ok).Should().Be(5);
        AssertAllConflicts(results, "only 0");
        (await QuantityAsync(item.Id)).Should().Be(0);
        await using var read = database.NewContext();
        (await read.StockMovements.CountAsync(m => m.StockItemId == item.Id)).Should().Be(5);
    }

    [IntegrationFact]
    public async Task Concurrent_writers_without_retry_only_ever_surface_conflicts_and_stay_consistent()
    {
        var tenant = Guid.NewGuid();
        var user = new CurrentUser("mgr", tenant, ["manager"]);
        var item = await SeedAsync(tenant, 100);

        var results = await RunConcurrentlyAsync(10, _ => MoveAsync(user, item.Id, "OUT", 1));

        var ok = results.Count(r => r.Ok);
        ok.Should().BeGreaterThanOrEqualTo(1);
        AssertAllConflicts(results, ConcurrentMessage);
        (await QuantityAsync(item.Id)).Should().Be(100 - ok);
        await using var read = database.NewContext();
        (await read.StockMovements.CountAsync(m => m.StockItemId == item.Id)).Should().Be(ok);
    }

    [IntegrationFact]
    public async Task Same_order_consumed_concurrently_is_applied_exactly_once()
    {
        var tenant = Guid.NewGuid();
        var item = await SeedAsync(tenant, 10);
        var orderId = Guid.NewGuid();

        var outcomes = new System.Collections.Concurrent.ConcurrentBag<string>();
        var results = await RunConcurrentlyAsync(6, async _ =>
            outcomes.Add((await ConsumeAsync(orderId, tenant, new ConsumptionLine(item.Id, 4))).Status));

        outcomes.Count(s => s == "APPLIED").Should().Be(1);
        outcomes.Distinct().Should().BeSubsetOf(["APPLIED", "ALREADY_APPLIED"]);
        AssertAllConflicts(results, "concurrent");
        (await QuantityAsync(item.Id)).Should().Be(6);
        await using var read = database.NewContext();
        (await read.OrderConsumptions.CountAsync(c => c.OrderId == orderId)).Should().Be(1);
        (await read.StockMovements.CountAsync(m => m.StockItemId == item.Id)).Should().Be(1);
    }

    [IntegrationFact]
    public async Task Many_orders_on_scarce_stock_clamp_at_zero_and_account_for_every_unit()
    {
        var tenant = Guid.NewGuid();
        var item = await SeedAsync(tenant, 10, min: 3, max: 10);

        var results = await RunConcurrentlyAsync(15, async _ =>
        {
            var orderId = Guid.NewGuid();
            while (true)
            {
                try
                {
                    await ConsumeAsync(orderId, tenant, new ConsumptionLine(item.Id, 1));
                    return;
                }
                catch (DomainException ex) when (ex.Message.Contains(ConcurrentMessage) || ex.Message.Contains("concurrent request"))
                {
                    // Lost the race: loop and try again.
                }
            }
        });

        results.Should().OnlyContain(r => r.Ok);
        (await QuantityAsync(item.Id)).Should().Be(0);
        await using var read = database.NewContext();
        var movements = await read.StockMovements.Where(m => m.StockItemId == item.Id).ToListAsync();
        movements.Should().HaveCount(15);
        movements.Sum(m => m.Quantity).Should().Be(10);
        movements.Sum(m => m.Shortfall).Should().Be(5);
        // Low-stock rule: concurrent consumers must not pile up duplicate pending requests.
        (await read.ReplenishmentRequests.CountAsync(r => r.StockItemId == item.Id && r.Status == ReplenishmentStatus.Pending))
            .Should().Be(1);
    }
}
