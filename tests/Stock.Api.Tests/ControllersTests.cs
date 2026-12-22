using System.Security.Claims;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Stock.Api.Controllers;
using Stock.Application.Common;
using Stock.Application.Orders;
using Stock.Application.Replenishments;
using Stock.Application.Stocks;
using Stock.Domain.Entities;

namespace Stock.Api.Tests;

public class ControllersTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid ItemId = Guid.NewGuid();
    private readonly Mock<IMediator> _mediator = new();

    private static T WithUser<T>(T controller) where T : ControllerBase
    {
        var identity = new ClaimsIdentity(
            [new Claim("sub", "user-1"), new Claim("tenant_id", Tenant.ToString()), new Claim("role_slugs", "manager")], "test");
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) } };
        return controller;
    }

    private static StockItemDto ItemDto => new(ItemId, Tenant, "Flour", "kg", 1, 0, 5, false, DateTimeOffset.UtcNow);

    private static ReplenishmentRequestDto RequestDto(Guid id) =>
        new(id, Tenant, ItemId, 3, "PENDING", "user-1", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    [Fact]
    public async Task Stocks_list_and_get_send_queries_with_the_caller()
    {
        _mediator.Setup(m => m.Send(It.IsAny<GetStocksQuery>(), It.IsAny<CancellationToken>())).ReturnsAsync([ItemDto]);
        _mediator.Setup(m => m.Send(It.IsAny<GetStockByIdQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockItemDetailDto(ItemDto, []));
        var controller = WithUser(new StocksController(_mediator.Object));

        var list = await controller.List(Tenant, default);
        var get = await controller.GetById(ItemId, default);

        list.Should().BeOfType<OkObjectResult>();
        get.Should().BeOfType<OkObjectResult>();
        _mediator.Verify(m => m.Send(
            It.Is<GetStocksQuery>(q => q.User.UserId == "user-1" && q.TenantId == Tenant && q.User.IsManager),
            It.IsAny<CancellationToken>()), Times.Once);
        _mediator.Verify(m => m.Send(It.Is<GetStockByIdQuery>(q => q.Id == ItemId), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Stocks_create_returns_201_pointing_at_the_new_item()
    {
        _mediator.Setup(m => m.Send(It.IsAny<CreateStockItemCommand>(), It.IsAny<CancellationToken>())).ReturnsAsync(ItemDto);
        var controller = WithUser(new StocksController(_mediator.Object));

        var result = await controller.Create(new StocksController.CreateStockItemBody("Flour", "kg", 1, 0, 5, null), default);

        var created = result.Should().BeOfType<CreatedAtActionResult>().Subject;
        created.ActionName.Should().Be(nameof(StocksController.GetById));
        created.RouteValues!["id"].Should().Be(ItemId);
        _mediator.Verify(m => m.Send(
            It.Is<CreateStockItemCommand>(c => c.Name == "Flour" && c.Unit == "kg" && c.ThresholdMax == 5),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Stocks_update_delete_usage_and_movement()
    {
        _mediator.Setup(m => m.Send(It.IsAny<UpdateStockItemCommand>(), It.IsAny<CancellationToken>())).ReturnsAsync(ItemDto);
        _mediator.Setup(m => m.Send(It.IsAny<GetStockUsageQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StockItemUsageResponse([], false, false, false, false));
        var movement = new StockMovementDto(Guid.NewGuid(), ItemId, "IN", 1, "r", DateTimeOffset.UtcNow, "user-1", 0);
        _mediator.Setup(m => m.Send(It.IsAny<RegisterMovementCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MovementResultDto(movement, ItemDto, null));
        var controller = WithUser(new StocksController(_mediator.Object));

        (await controller.Update(ItemId, new StocksController.UpdateStockItemBody("Flour", "kg", 1, 0, 5), default))
            .Should().BeOfType<OkObjectResult>();
        (await controller.Delete(ItemId, default)).Should().BeOfType<NoContentResult>();
        (await controller.Usage(ItemId, default)).Should().BeOfType<OkObjectResult>();
        var moved = await controller.RegisterMovement(ItemId, new StocksController.MovementBody("IN", 1, "r"), default);

        moved.Should().BeOfType<CreatedResult>().Which.Location.Should().Be($"/api/stocks/{ItemId}");
        _mediator.Verify(m => m.Send(It.Is<DeleteStockItemCommand>(c => c.Id == ItemId), It.IsAny<CancellationToken>()), Times.Once);
        _mediator.Verify(m => m.Send(It.Is<RegisterMovementCommand>(c => c.Type == "IN" && c.Reason == "r"), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Replenishment_controller_list_create_and_status()
    {
        var id = Guid.NewGuid();
        _mediator.Setup(m => m.Send(It.IsAny<GetReplenishmentRequestsQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([RequestDto(id)]);
        _mediator.Setup(m => m.Send(It.IsAny<CreateReplenishmentRequestCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(RequestDto(id));
        _mediator.Setup(m => m.Send(It.IsAny<UpdateReplenishmentStatusCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(RequestDto(id));
        var controller = WithUser(new ReplenishmentRequestsController(_mediator.Object));

        (await controller.List(null, default)).Should().BeOfType<OkObjectResult>();
        (await controller.Create(new ReplenishmentRequestsController.CreateBody(ItemId, 3), default))
            .Should().BeOfType<CreatedResult>().Which.Location.Should().Be($"/api/replenishment-requests/{id}");
        (await controller.UpdateStatus(id, new ReplenishmentRequestsController.StatusBody("APPROVED"), default))
            .Should().BeOfType<OkObjectResult>();
        _mediator.Verify(m => m.Send(
            It.Is<UpdateReplenishmentStatusCommand>(c => c.RequestId == id && c.Status == "APPROVED"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Internal_controller_forwards_order_calls()
    {
        var order = Guid.NewGuid();
        IReadOnlyList<ConsumptionLine> lines = [new ConsumptionLine(ItemId, 2)];
        _mediator.Setup(m => m.Send(It.IsAny<CheckAvailabilityQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AvailabilityDto(true, []));
        _mediator.Setup(m => m.Send(It.IsAny<ConsumeOrderCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConsumeResultDto("APPLIED", []));
        _mediator.Setup(m => m.Send(It.IsAny<RestoreOrderCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RestoreResultDto("RESTORED"));
        var controller = new InternalStocksController(_mediator.Object);

        (await controller.Check(new InternalStocksController.CheckBody(Tenant, lines), default)).Should().BeOfType<OkObjectResult>();
        (await controller.Consume(new InternalStocksController.ConsumeBody(order, Tenant, lines), default)).Should().BeOfType<OkObjectResult>();
        (await controller.Restore(new InternalStocksController.RestoreBody(order, Tenant), default)).Should().BeOfType<OkObjectResult>();

        _mediator.Verify(m => m.Send(It.Is<ConsumeOrderCommand>(c => c.OrderId == order && c.Lines.Count == 1), It.IsAny<CancellationToken>()), Times.Once);
        _mediator.Verify(m => m.Send(It.Is<RestoreOrderCommand>(c => c.OrderId == order && c.TenantId == Tenant), It.IsAny<CancellationToken>()), Times.Once);
    }
}
