using FluentAssertions;
using Moq;
using Stock.Application.Common;
using Stock.Application.Replenishments;
using Stock.Application.Stocks;
using Stock.Domain.Entities;
using Stock.Domain.Errors;
using Stock.Domain.Repositories;

namespace Stock.Application.Tests;

public class QueryAndCreateHandlersTests
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly CurrentUser Manager = new("mgr-1", TenantId, ["manager"]);
    private static readonly CurrentUser Admin = new("adm-1", null, ["admin"]);
    private static readonly CurrentUser OtherManager = new("mgr-2", Guid.NewGuid(), ["manager"]);

    private readonly Mock<IStockItemRepository> _stocks = new();
    private readonly Mock<IReplenishmentRequestRepository> _replenishments = new();
    private readonly Mock<IOrderConsumptionRepository> _orders = new();
    private readonly Mock<IRecipeUsageClient> _recipes = new();
    private readonly Mock<IUnitOfWork> _uow = new();

    private StockItem SetupItem()
    {
        var item = new StockItem(TenantId, "Tomatoes", "kg", 20, 5, 50);
        _stocks.Setup(s => s.GetByIdAsync(item.Id, It.IsAny<CancellationToken>())).ReturnsAsync(item);
        return item;
    }

    [Fact]
    public async Task Create_stock_item_uses_the_manager_tenant_and_saves()
    {
        var handler = new CreateStockItemHandler(_stocks.Object, _uow.Object);

        var dto = await handler.Handle(new CreateStockItemCommand(Manager, "Flour", "kg", 10, 2, 20), default);

        dto.TenantId.Should().Be(TenantId);
        dto.Name.Should().Be("Flour");
        _stocks.Verify(s => s.AddAsync(It.Is<StockItem>(i => i.TenantId == TenantId), It.IsAny<CancellationToken>()), Times.Once);
        _uow.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Admin_creates_a_stock_item_for_the_requested_tenant()
    {
        var handler = new CreateStockItemHandler(_stocks.Object, _uow.Object);

        var dto = await handler.Handle(new CreateStockItemCommand(Admin, "Flour", "kg", 10, 2, 20, TenantId), default);

        dto.TenantId.Should().Be(TenantId);
    }

    [Fact]
    public async Task Admin_without_tenant_cannot_create()
    {
        var handler = new CreateStockItemHandler(_stocks.Object, _uow.Object);

        var act = () => handler.Handle(new CreateStockItemCommand(Admin, "Flour", "kg", 10, 2, 20), default);

        (await act.Should().ThrowAsync<DomainException>()).Which.Code.Should().Be(DomainErrorCode.Forbidden);
    }

    [Fact]
    public async Task List_stocks_returns_the_tenant_items_as_dtos()
    {
        var item = new StockItem(TenantId, "Tomatoes", "kg", 1, 5, 50);
        _stocks.Setup(s => s.ListByTenantAsync(TenantId, It.IsAny<CancellationToken>())).ReturnsAsync([item]);

        var result = await new GetStocksHandler(_stocks.Object).Handle(new GetStocksQuery(Manager), default);

        result.Should().ContainSingle().Which.IsBelowMinimum.Should().BeTrue();
    }

    [Fact]
    public async Task Get_by_id_returns_item_with_movements_newest_first()
    {
        var item = SetupItem();
        item.ApplyMovement(MovementType.In, 1, "first", "mgr-1");
        await Task.Delay(5);
        item.ApplyMovement(MovementType.In, 1, "second", "mgr-1");

        var result = await new GetStockByIdHandler(_stocks.Object).Handle(new GetStockByIdQuery(Manager, item.Id), default);

        result.Item.Id.Should().Be(item.Id);
        result.Movements.Select(m => m.Reason).Should().ContainInOrder("second", "first");
    }

    [Fact]
    public async Task Get_by_id_unknown_is_not_found_and_foreign_is_forbidden()
    {
        var item = SetupItem();
        var handler = new GetStockByIdHandler(_stocks.Object);

        var unknown = () => handler.Handle(new GetStockByIdQuery(Manager, Guid.NewGuid()), default);
        var foreign = () => handler.Handle(new GetStockByIdQuery(OtherManager, item.Id), default);

        (await unknown.Should().ThrowAsync<DomainException>()).Which.Code.Should().Be(DomainErrorCode.NotFound);
        (await foreign.Should().ThrowAsync<DomainException>()).Which.Code.Should().Be(DomainErrorCode.Forbidden);
    }

    [Fact]
    public async Task Usage_reports_dishes_and_lock_state()
    {
        var item = SetupItem();
        _recipes.Setup(r => r.GetDishesUsingAsync(TenantId, item.Id, It.IsAny<CancellationToken>())).ReturnsAsync(["Pizza"]);
        var inspector = new StockUsageInspector(_replenishments.Object, _orders.Object, _recipes.Object);

        var result = await new GetStockUsageHandler(_stocks.Object, inspector)
            .Handle(new GetStockUsageQuery(Manager, item.Id), default);

        result.Dishes.Should().Equal("Pizza");
        result.IsLocked.Should().BeTrue();
        result.HasMovements.Should().BeFalse();
    }

    [Fact]
    public async Task Usage_of_unknown_or_foreign_item_is_rejected()
    {
        var item = SetupItem();
        var inspector = new StockUsageInspector(_replenishments.Object, _orders.Object, _recipes.Object);
        var handler = new GetStockUsageHandler(_stocks.Object, inspector);

        var unknown = () => handler.Handle(new GetStockUsageQuery(Manager, Guid.NewGuid()), default);
        var foreign = () => handler.Handle(new GetStockUsageQuery(OtherManager, item.Id), default);

        (await unknown.Should().ThrowAsync<DomainException>()).Which.Code.Should().Be(DomainErrorCode.NotFound);
        (await foreign.Should().ThrowAsync<DomainException>()).Which.Code.Should().Be(DomainErrorCode.Forbidden);
    }

    [Fact]
    public async Task Create_replenishment_request_is_pending_for_the_item_tenant()
    {
        var item = SetupItem();
        var handler = new CreateReplenishmentRequestHandler(_stocks.Object, _replenishments.Object, _uow.Object);

        var dto = await handler.Handle(new CreateReplenishmentRequestCommand(Manager, item.Id, 12), default);

        dto.Status.Should().Be("PENDING");
        dto.TenantId.Should().Be(TenantId);
        dto.RequestedBy.Should().Be("mgr-1");
        dto.IsAutomatic.Should().BeFalse();
        _replenishments.Verify(r => r.AddAsync(It.IsAny<ReplenishmentRequest>(), It.IsAny<CancellationToken>()), Times.Once);
        _uow.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Create_replenishment_request_rejects_unknown_and_foreign_items()
    {
        var item = SetupItem();
        var handler = new CreateReplenishmentRequestHandler(_stocks.Object, _replenishments.Object, _uow.Object);

        var unknown = () => handler.Handle(new CreateReplenishmentRequestCommand(Manager, Guid.NewGuid(), 1), default);
        var foreign = () => handler.Handle(new CreateReplenishmentRequestCommand(OtherManager, item.Id, 1), default);

        (await unknown.Should().ThrowAsync<DomainException>()).Which.Code.Should().Be(DomainErrorCode.NotFound);
        (await foreign.Should().ThrowAsync<DomainException>()).Which.Code.Should().Be(DomainErrorCode.Forbidden);
        _uow.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Admin_without_filter_lists_every_replenishment_request()
    {
        var request = new ReplenishmentRequest(TenantId, Guid.NewGuid(), 3, "x");
        _replenishments.Setup(r => r.ListAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([request]);

        var result = await new GetReplenishmentRequestsHandler(_replenishments.Object)
            .Handle(new GetReplenishmentRequestsQuery(Admin), default);

        result.Should().ContainSingle().Which.Id.Should().Be(request.Id);
        _replenishments.Verify(r => r.ListByTenantAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Manager_and_filtered_admin_list_only_one_tenant()
    {
        var request = new ReplenishmentRequest(TenantId, Guid.NewGuid(), 3, "x");
        _replenishments.Setup(r => r.ListByTenantAsync(TenantId, It.IsAny<CancellationToken>())).ReturnsAsync([request]);
        var handler = new GetReplenishmentRequestsHandler(_replenishments.Object);

        var asManager = await handler.Handle(new GetReplenishmentRequestsQuery(Manager), default);
        var asAdmin = await handler.Handle(new GetReplenishmentRequestsQuery(Admin, TenantId), default);

        asManager.Should().ContainSingle();
        asAdmin.Should().ContainSingle();
        _replenishments.Verify(r => r.ListAllAsync(It.IsAny<CancellationToken>()), Times.Never);
    }
}
