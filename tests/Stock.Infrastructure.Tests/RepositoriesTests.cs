using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Stock.Domain.Entities;
using Stock.Infrastructure.Persistence;

namespace Stock.Infrastructure.Tests;

public class RepositoriesTests
{
    private static readonly Guid Tenant = Guid.NewGuid();

    private static StockDbContext NewContext(string? name = null) =>
        new(new DbContextOptionsBuilder<StockDbContext>()
            .UseInMemoryDatabase(name ?? Guid.NewGuid().ToString())
            .Options);

    [Fact]
    public async Task Stock_item_roundtrip_with_movements()
    {
        var dbName = Guid.NewGuid().ToString();
        var item = new StockItem(Tenant, "Tomatoes", "kg", 10, 2, 20);
        var movement = item.ApplyMovement(MovementType.In, 5, "delivery", "mgr").Movement;
        await using (var db = NewContext(dbName))
        {
            var repo = new StockItemRepository(db);
            await repo.AddAsync(item);
            await repo.AddMovementAsync(movement);
            await new UnitOfWork(db).SaveChangesAsync();
        }

        await using var read = NewContext(dbName);
        var loaded = await new StockItemRepository(read).GetByIdAsync(item.Id);

        loaded.Should().NotBeNull();
        loaded!.QuantityOnHand.Should().Be(15);
        loaded.Movements.Should().ContainSingle().Which.Reason.Should().Be("delivery");
    }

    [Fact]
    public async Task Get_by_id_returns_null_when_missing()
    {
        await using var db = NewContext();
        (await new StockItemRepository(db).GetByIdAsync(Guid.NewGuid())).Should().BeNull();
    }

    [Fact]
    public async Task List_by_tenant_filters_and_sorts_by_name()
    {
        await using var db = NewContext();
        var repo = new StockItemRepository(db);
        await repo.AddAsync(new StockItem(Tenant, "Zucchini", "kg", 1, 0, 5));
        await repo.AddAsync(new StockItem(Tenant, "Apples", "kg", 1, 0, 5));
        await repo.AddAsync(new StockItem(Guid.NewGuid(), "Other", "kg", 1, 0, 5));
        await db.SaveChangesAsync();

        var result = await repo.ListByTenantAsync(Tenant);

        result.Select(i => i.Name).Should().Equal("Apples", "Zucchini");
    }

    [Fact]
    public async Task Get_by_ids_dedupes_and_ignores_unknown_ids()
    {
        await using var db = NewContext();
        var repo = new StockItemRepository(db);
        var a = new StockItem(Tenant, "A", "kg", 1, 0, 5);
        var b = new StockItem(Tenant, "B", "kg", 1, 0, 5);
        await repo.AddAsync(a);
        await repo.AddAsync(b);
        await db.SaveChangesAsync();

        var result = await repo.GetByIdsAsync([a.Id, a.Id, Guid.NewGuid()]);

        result.Should().ContainSingle().Which.Id.Should().Be(a.Id);
    }

    [Fact]
    public async Task Remove_deletes_the_item()
    {
        await using var db = NewContext();
        var repo = new StockItemRepository(db);
        var item = new StockItem(Tenant, "A", "kg", 1, 0, 5);
        await repo.AddAsync(item);
        await db.SaveChangesAsync();

        repo.Remove(item);
        await db.SaveChangesAsync();

        (await repo.GetByIdAsync(item.Id)).Should().BeNull();
    }

    [Fact]
    public async Task Name_exists_is_scoped_to_tenant_trimmed_and_excludes_self()
    {
        await using var db = NewContext();
        var repo = new StockItemRepository(db);
        var item = new StockItem(Tenant, "Flour", "kg", 1, 0, 5);
        await repo.AddAsync(item);
        await db.SaveChangesAsync();

        (await repo.NameExistsAsync(Tenant, "  Flour ", Guid.NewGuid())).Should().BeTrue();
        (await repo.NameExistsAsync(Tenant, "Flour", item.Id)).Should().BeFalse();
        (await repo.NameExistsAsync(Guid.NewGuid(), "Flour", Guid.NewGuid())).Should().BeFalse();
        (await repo.NameExistsAsync(Tenant, "Sugar", Guid.NewGuid())).Should().BeFalse();
    }

    [Fact]
    public async Task Replenishment_repository_queries()
    {
        await using var db = NewContext();
        var repo = new ReplenishmentRequestRepository(db);
        var itemId = Guid.NewGuid();
        var older = new ReplenishmentRequest(Tenant, itemId, 5, "m");
        await Task.Delay(5);
        var newer = new ReplenishmentRequest(Tenant, itemId, 6, "m");
        var foreign = new ReplenishmentRequest(Guid.NewGuid(), Guid.NewGuid(), 1, "m");
        foreach (var r in new[] { older, newer, foreign })
        {
            await repo.AddAsync(r);
        }

        await db.SaveChangesAsync();

        (await repo.GetByIdAsync(older.Id))!.Id.Should().Be(older.Id);
        (await repo.GetByIdAsync(Guid.NewGuid())).Should().BeNull();
        (await repo.ListByTenantAsync(Tenant)).Select(r => r.Id).Should().Equal(newer.Id, older.Id);
        (await repo.ListAllAsync()).Should().HaveCount(3);
        (await repo.AnyForItemAsync(itemId)).Should().BeTrue();
        (await repo.AnyForItemAsync(Guid.NewGuid())).Should().BeFalse();
        (await repo.HasPendingForItemAsync(itemId)).Should().BeTrue();

        older.TransitionTo(ReplenishmentStatus.Cancelled);
        newer.TransitionTo(ReplenishmentStatus.Cancelled);
        await db.SaveChangesAsync();
        (await repo.HasPendingForItemAsync(itemId)).Should().BeFalse();
    }

    [Fact]
    public async Task Order_consumption_repository_roundtrip_and_line_lookup()
    {
        var dbName = Guid.NewGuid().ToString();
        var orderId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        await using (var db = NewContext(dbName))
        {
            await new OrderConsumptionRepository(db).AddAsync(
                OrderConsumption.Applied(orderId, Tenant, [new ConsumptionLine(itemId, 2.5m)]));
            await db.SaveChangesAsync();
        }

        await using var read = NewContext(dbName);
        var repo = new OrderConsumptionRepository(read);

        var loaded = await repo.GetByOrderIdAsync(orderId);
        loaded.Should().NotBeNull();
        loaded!.Lines.Should().ContainSingle().Which.Quantity.Should().Be(2.5m);
        (await repo.GetByOrderIdAsync(Guid.NewGuid())).Should().BeNull();
        (await repo.AnyForStockItemAsync(itemId)).Should().BeTrue();
        (await repo.AnyForStockItemAsync(Guid.NewGuid())).Should().BeFalse();
    }
}
