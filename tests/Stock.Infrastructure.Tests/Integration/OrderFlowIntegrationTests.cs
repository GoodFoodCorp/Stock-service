using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Stock.Application.Orders;
using Stock.Domain.Entities;
using Stock.Domain.Errors;
using Stock.Infrastructure.Persistence;

namespace Stock.Infrastructure.Tests.Integration;

/// <summary>Order consumption / restore handlers against the real database.</summary>
[Trait("Category", "Integration")]
public class OrderFlowIntegrationTests(TestDatabase database) : IClassFixture<TestDatabase>
{
    private async Task<StockItem> SeedAsync(Guid tenant, decimal qty, decimal min = 0, decimal max = 100)
    {
        var item = new StockItem(tenant, $"Item {Guid.NewGuid():N}", "kg", qty, min, max);
        await using var db = database.NewContext();
        db.StockItems.Add(item);
        await db.SaveChangesAsync();
        return item;
    }

    private async Task<ConsumeResultDto> ConsumeAsync(Guid orderId, Guid tenant, params ConsumptionLine[] lines)
    {
        await using var db = database.NewContext();
        return await new ConsumeOrderHandler(
            new StockItemRepository(db), new ReplenishmentRequestRepository(db),
            new OrderConsumptionRepository(db), new UnitOfWork(db))
            .Handle(new ConsumeOrderCommand(orderId, tenant, lines), default);
    }

    private async Task<string> RestoreAsync(Guid orderId, Guid tenant)
    {
        await using var db = database.NewContext();
        return (await new RestoreOrderHandler(
            new StockItemRepository(db), new OrderConsumptionRepository(db), new UnitOfWork(db))
            .Handle(new RestoreOrderCommand(orderId, tenant), default)).Status;
    }

    private async Task<StockItem> ReloadAsync(Guid id)
    {
        await using var db = database.NewContext();
        return await db.StockItems.Include(i => i.Movements).AsNoTracking().SingleAsync(i => i.Id == id);
    }

    [IntegrationFact]
    public async Task Shortfall_is_clamped_persisted_and_restore_gives_back_only_what_was_taken()
    {
        var tenant = Guid.NewGuid();
        var item = await SeedAsync(tenant, 4, min: 1, max: 10);
        var orderId = Guid.NewGuid();

        var result = await ConsumeAsync(orderId, tenant, new ConsumptionLine(item.Id, 10));

        result.Status.Should().Be("APPLIED");
        result.Shortfalls.Should().ContainSingle().Which.Should().Be(new ShortfallDto(item.Id, 6));
        var afterConsume = await ReloadAsync(item.Id);
        afterConsume.QuantityOnHand.Should().Be(0);
        var movement = afterConsume.Movements.Should().ContainSingle().Which;
        (movement.Type, movement.Quantity, movement.Shortfall).Should().Be((MovementType.Out, 4m, 6m));
        movement.Reason.Should().Be($"Order {orderId}");

        await using (var db = database.NewContext())
        {
            // Below minimum: exactly one automatic request, refilling up to the max.
            var auto = await db.ReplenishmentRequests.SingleAsync(r => r.StockItemId == item.Id);
            (auto.IsAutomatic, auto.Status, auto.QuantityRequested).Should().Be((true, ReplenishmentStatus.Pending, 10m));
        }

        (await RestoreAsync(orderId, tenant)).Should().Be("RESTORED");
        (await ReloadAsync(item.Id)).QuantityOnHand.Should().Be(4); // not 10
        (await RestoreAsync(orderId, tenant)).Should().Be("ALREADY_RESTORED");
        (await ReloadAsync(item.Id)).QuantityOnHand.Should().Be(4);
    }

    [IntegrationFact]
    public async Task Consuming_twice_is_idempotent()
    {
        var tenant = Guid.NewGuid();
        var item = await SeedAsync(tenant, 10);
        var orderId = Guid.NewGuid();

        (await ConsumeAsync(orderId, tenant, new ConsumptionLine(item.Id, 3))).Status.Should().Be("APPLIED");
        (await ConsumeAsync(orderId, tenant, new ConsumptionLine(item.Id, 3))).Status.Should().Be("ALREADY_APPLIED");

        (await ReloadAsync(item.Id)).QuantityOnHand.Should().Be(7);
    }

    [IntegrationFact]
    public async Task Duplicate_lines_are_summed_and_an_empty_item_gets_a_zero_line()
    {
        var tenant = Guid.NewGuid();
        var full = await SeedAsync(tenant, 10);
        var empty = await SeedAsync(tenant, 0);
        var orderId = Guid.NewGuid();

        var result = await ConsumeAsync(orderId, tenant,
            new ConsumptionLine(full.Id, 2), new ConsumptionLine(full.Id, 3), new ConsumptionLine(empty.Id, 1));

        result.Shortfalls.Should().ContainSingle().Which.Should().Be(new ShortfallDto(empty.Id, 1));
        (await ReloadAsync(full.Id)).QuantityOnHand.Should().Be(5);
        (await RestoreAsync(orderId, tenant)).Should().Be("RESTORED");
        (await ReloadAsync(full.Id)).QuantityOnHand.Should().Be(10);
        (await ReloadAsync(empty.Id)).QuantityOnHand.Should().Be(0);
    }

    [IntegrationFact]
    public async Task Cancellation_arriving_first_blocks_the_late_consumption()
    {
        var tenant = Guid.NewGuid();
        var item = await SeedAsync(tenant, 10);
        var orderId = Guid.NewGuid();

        (await RestoreAsync(orderId, tenant)).Should().Be("CANCELLED_BEFORE_CONSUME");
        (await ConsumeAsync(orderId, tenant, new ConsumptionLine(item.Id, 3))).Status.Should().Be("SKIPPED_CANCELLED");

        (await ReloadAsync(item.Id)).QuantityOnHand.Should().Be(10);
    }

    [IntegrationFact]
    public async Task A_bad_line_leaves_nothing_half_applied_and_other_tenants_stay_hidden()
    {
        var tenant = Guid.NewGuid();
        var mine = await SeedAsync(tenant, 10);
        var foreign = await SeedAsync(Guid.NewGuid(), 10);
        var orderId = Guid.NewGuid();

        var act = () => ConsumeAsync(orderId, tenant, new ConsumptionLine(mine.Id, 3), new ConsumptionLine(foreign.Id, 1));

        (await act.Should().ThrowAsync<DomainException>()).Which.Code.Should().Be(DomainErrorCode.NotFound);
        (await ReloadAsync(mine.Id)).QuantityOnHand.Should().Be(10);
        (await ReloadAsync(foreign.Id)).QuantityOnHand.Should().Be(10);
        await using var db = database.NewContext();
        (await db.OrderConsumptions.AnyAsync(c => c.OrderId == orderId)).Should().BeFalse();

        // Another tenant cannot read or cancel an existing order either.
        await ConsumeAsync(orderId, tenant, new ConsumptionLine(mine.Id, 3));
        var other = Guid.NewGuid();
        (await ((Func<Task>)(() => ConsumeAsync(orderId, other, new ConsumptionLine(mine.Id, 1)))).Should().ThrowAsync<DomainException>())
            .Which.Code.Should().Be(DomainErrorCode.NotFound);
        (await ((Func<Task>)(() => RestoreAsync(orderId, other))).Should().ThrowAsync<DomainException>())
            .Which.Code.Should().Be(DomainErrorCode.NotFound);
    }
}
