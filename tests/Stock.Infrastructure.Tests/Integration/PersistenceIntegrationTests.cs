using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Stock.Application.Common;
using Stock.Application.Stocks;
using Stock.Domain.Entities;
using Stock.Domain.Errors;
using Stock.Infrastructure.Persistence;

namespace Stock.Infrastructure.Tests.Integration;

[Trait("Category", "Integration")]
public class PersistenceIntegrationTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private static async Task SaveAsync(StockDbContext db) => await new UnitOfWork(db).SaveChangesAsync();

    private static StockItem NewItem(Guid tenant, string name, decimal qty = 10, decimal min = 2, decimal max = 20) =>
        new(tenant, name, "kg", qty, min, max);

    [IntegrationFact]
    public async Task Unique_name_per_tenant_is_enforced_by_the_database()
    {
        var tenant = Guid.NewGuid();
        await using (var db = database.NewContext())
        {
            db.StockItems.Add(NewItem(tenant, "Flour"));
            db.StockItems.Add(NewItem(Guid.NewGuid(), "Flour")); // same name, another tenant: allowed
            await SaveAsync(db);
        }

        await using var dup = database.NewContext();
        dup.StockItems.Add(NewItem(tenant, "Flour"));

        var ex = (await ((Func<Task>)(() => SaveAsync(dup))).Should().ThrowAsync<DomainException>()).Which;
        ex.Code.Should().Be(DomainErrorCode.Conflict);
        ex.Message.Should().Contain("concurrent request");
    }

    [IntegrationFact]
    public async Task Name_exists_check_matches_the_trimmed_stored_name()
    {
        var tenant = Guid.NewGuid();
        var item = NewItem(tenant, "  Butter  ");
        await using (var db = database.NewContext())
        {
            db.StockItems.Add(item);
            await SaveAsync(db);
        }

        await using var read = database.NewContext();
        var repo = new StockItemRepository(read);
        (await repo.NameExistsAsync(tenant, " Butter ", Guid.Empty)).Should().BeTrue();
        (await repo.NameExistsAsync(tenant, "Butter", item.Id)).Should().BeFalse();
        (await repo.NameExistsAsync(Guid.NewGuid(), "Butter", Guid.Empty)).Should().BeFalse();
    }

    [IntegrationFact]
    public async Task Quantities_keep_three_decimals_and_enums_are_stored_as_text()
    {
        var item = NewItem(Guid.NewGuid(), "Saffron", qty: 1234.567m, min: 0.001m, max: 99999.999m);
        var movement = item.ApplyMovement(MovementType.Out, 0.007m, "pinch", "mgr").Movement;
        await using (var db = database.NewContext())
        {
            var repo = new StockItemRepository(db);
            await repo.AddAsync(item);
            await repo.AddMovementAsync(movement);
            await SaveAsync(db);
        }

        await using var read = database.NewContext();
        var loaded = await new StockItemRepository(read).GetByIdAsync(item.Id);
        loaded!.QuantityOnHand.Should().Be(1234.560m);
        loaded.ThresholdMin.Should().Be(0.001m);
        loaded.ThresholdMax.Should().Be(99999.999m);
        loaded.Movements.Single().Quantity.Should().Be(0.007m);

        (await database.ScalarAsync<string>(
            "SELECT \"Type\" FROM stock_movements WHERE \"Id\" = @id", new NpgsqlParameter("id", movement.Id)))
            .Should().Be("Out");
    }

    [IntegrationFact]
    public async Task Deleting_an_item_cascades_to_its_movements_only()
    {
        var doomed = NewItem(Guid.NewGuid(), "Doomed");
        var kept = NewItem(Guid.NewGuid(), "Kept");
        await using (var db = database.NewContext())
        {
            var repo = new StockItemRepository(db);
            await repo.AddAsync(doomed);
            await repo.AddAsync(kept);
            await repo.AddMovementAsync(doomed.ApplyMovement(MovementType.In, 1, "a", "u").Movement);
            await repo.AddMovementAsync(kept.ApplyMovement(MovementType.In, 1, "b", "u").Movement);
            await SaveAsync(db);
        }

        await using (var db = database.NewContext())
        {
            var repo = new StockItemRepository(db);
            repo.Remove((await repo.GetByIdAsync(doomed.Id))!);
            await SaveAsync(db);
        }

        await using var read = database.NewContext();
        (await read.StockMovements.CountAsync(m => m.StockItemId == doomed.Id)).Should().Be(0);
        (await read.StockMovements.CountAsync(m => m.StockItemId == kept.Id)).Should().Be(1);
    }

    [IntegrationFact]
    public async Task Movement_history_is_returned_newest_first_with_shortfall()
    {
        var tenant = Guid.NewGuid();
        var user = new CurrentUser("mgr", tenant, ["manager"]);
        var item = NewItem(tenant, "Rice", qty: 5, min: 1, max: 50);
        await using (var db = database.NewContext())
        {
            var repo = new StockItemRepository(db);
            await repo.AddAsync(item);
            await SaveAsync(db);
        }

        foreach (var (type, qty) in new[] { (MovementType.In, 5m), (MovementType.Out, 3m), (MovementType.Adjustment, 7m) })
        {
            await using var db = database.NewContext();
            var handler = new RegisterMovementHandler(
                new StockItemRepository(db), new ReplenishmentRequestRepository(db), new UnitOfWork(db));
            await handler.Handle(new RegisterMovementCommand(user, item.Id, type.ToString().ToUpperInvariant(), qty, "r"), default);
            await Task.Delay(5); // distinct CreatedAt
        }

        await using var read = database.NewContext();
        var detail = await new GetStockByIdHandler(new StockItemRepository(read))
            .Handle(new GetStockByIdQuery(user, item.Id), default);

        detail.Item.QuantityOnHand.Should().Be(7);
        detail.Movements.Select(m => m.Type).Should().Equal("ADJUSTMENT", "OUT", "IN");
        detail.Movements.Select(m => m.Quantity).Should().Equal(7m, 3m, 5m);
        detail.Movements.Should().OnlyContain(m => m.Shortfall == 0);
    }

    [IntegrationFact]
    public async Task Replenishment_requests_are_filtered_ordered_and_track_pending_state()
    {
        var tenant = Guid.NewGuid();
        var item = NewItem(tenant, "Yeast");
        var first = new ReplenishmentRequest(tenant, item.Id, 5, "mgr");
        await Task.Delay(5);
        var second = new ReplenishmentRequest(tenant, item.Id, 8, "mgr", isAutomatic: true);
        await using (var db = database.NewContext())
        {
            db.StockItems.Add(item);
            var repo = new ReplenishmentRequestRepository(db);
            await repo.AddAsync(first);
            await repo.AddAsync(second);
            await repo.AddAsync(new ReplenishmentRequest(Guid.NewGuid(), Guid.NewGuid(), 1, "other"));
            await SaveAsync(db);
        }

        await using (var db = database.NewContext())
        {
            var repo = new ReplenishmentRequestRepository(db);
            (await repo.ListByTenantAsync(tenant)).Select(r => r.Id).Should().Equal(second.Id, first.Id);
            (await repo.ListAllAsync()).Count.Should().BeGreaterThanOrEqualTo(3);
            (await repo.HasPendingForItemAsync(item.Id)).Should().BeTrue();

            foreach (var r in await repo.ListByTenantAsync(tenant))
            {
                r.TransitionTo(ReplenishmentStatus.Cancelled);
            }

            await SaveAsync(db);
        }

        await using var read = database.NewContext();
        var reads = new ReplenishmentRequestRepository(read);
        (await reads.HasPendingForItemAsync(item.Id)).Should().BeFalse();
        (await reads.AnyForItemAsync(item.Id)).Should().BeTrue();
        (await reads.GetByIdAsync(first.Id))!.Status.Should().Be(ReplenishmentStatus.Cancelled);
        (await reads.GetByIdAsync(second.Id))!.IsAutomatic.Should().BeTrue();
    }

    [IntegrationFact]
    public async Task Order_consumption_lines_roundtrip_through_the_owned_table()
    {
        var tenant = Guid.NewGuid();
        var (a, b, orderId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await using (var db = database.NewContext())
        {
            var repo = new OrderConsumptionRepository(db);
            await repo.AddAsync(OrderConsumption.Applied(orderId, tenant, [new ConsumptionLine(a, 1.5m), new ConsumptionLine(b, 0m)]));
            await SaveAsync(db);
        }

        await using var read = database.NewContext();
        var reads = new OrderConsumptionRepository(read);
        var loaded = await reads.GetByOrderIdAsync(orderId);
        loaded!.Status.Should().Be(OrderConsumptionStatus.Applied);
        loaded.Lines.Should().BeEquivalentTo([new ConsumptionLine(a, 1.5m), new ConsumptionLine(b, 0m)]);
        (await reads.AnyForStockItemAsync(a)).Should().BeTrue();
        (await reads.AnyForStockItemAsync(Guid.NewGuid())).Should().BeFalse();
        (await reads.GetByOrderIdAsync(Guid.NewGuid())).Should().BeNull();
    }
}
