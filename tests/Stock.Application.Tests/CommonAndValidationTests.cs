using FluentAssertions;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Stock.Application.Common;
using Stock.Application.Orders;
using Stock.Application.Replenishments;
using Stock.Application.Stocks;
using Stock.Domain.Entities;
using Stock.Domain.Errors;
using Stock.Domain.Repositories;

namespace Stock.Application.Tests;

public class CommonAndValidationTests
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly CurrentUser Manager = new("m", TenantId, ["manager"]);
    private static readonly CurrentUser Admin = new("a", null, ["admin"]);
    private static readonly IReadOnlyList<ConsumptionLine> OneLine = [new ConsumptionLine(Guid.NewGuid(), 1)];

    [Fact]
    public void CurrentUser_exposes_role_flags()
    {
        Manager.IsManager.Should().BeTrue();
        Manager.IsAdmin.Should().BeFalse();
        Admin.IsAdmin.Should().BeTrue();
        Admin.IsManager.Should().BeFalse();
    }

    [Fact]
    public void ResolveTenant_rules()
    {
        var other = Guid.NewGuid();
        TenantAccess.ResolveTenant(Admin, other).Should().Be(other);
        TenantAccess.ResolveTenant(Manager, other).Should().Be(TenantId); // managers are locked to their tenant
        TenantAccess.ResolveTenant(Manager).Should().Be(TenantId);

        var noTenant = () => TenantAccess.ResolveTenant(new CurrentUser("x", Guid.Empty, ["manager"]));
        noTenant.Should().Throw<DomainException>().Which.Code.Should().Be(DomainErrorCode.Forbidden);
    }

    [Fact]
    public void EnsureCanAccess_rules()
    {
        TenantAccess.EnsureCanAccess(Admin, Guid.NewGuid());
        TenantAccess.EnsureCanAccess(Manager, TenantId);

        var act = () => TenantAccess.EnsureCanAccess(Manager, Guid.NewGuid());
        act.Should().Throw<DomainException>().Which.Code.Should().Be(DomainErrorCode.Forbidden);
    }

    [Fact]
    public void Dto_mapping_uppercases_enums_and_copies_fields()
    {
        var item = new StockItem(TenantId, "Tomatoes", "kg", 2, 5, 50);
        var move = item.ApplyMovement(MovementType.In, 3, "delivery", "m").Movement;
        var request = new ReplenishmentRequest(TenantId, item.Id, 4, "m", isAutomatic: true);

        var itemDto = item.ToDto();
        var moveDto = move.ToDto();
        var requestDto = request.ToDto();

        itemDto.Name.Should().Be("Tomatoes");
        itemDto.QuantityOnHand.Should().Be(5);
        moveDto.Type.Should().Be("IN");
        moveDto.Reason.Should().Be("delivery");
        requestDto.Status.Should().Be("PENDING");
        requestDto.IsAutomatic.Should().BeTrue();
    }

    private sealed record Ping : IRequest<string>;

    private sealed class PingValidator(bool valid, string message) : AbstractValidator<Ping>
    {
        public override FluentValidation.Results.ValidationResult Validate(ValidationContext<Ping> context) =>
            valid ? new() : new([new FluentValidation.Results.ValidationFailure("x", message)]);

        public override Task<FluentValidation.Results.ValidationResult> ValidateAsync(
            ValidationContext<Ping> context, CancellationToken cancellation = default) =>
            Task.FromResult(Validate(context));
    }

    [Fact]
    public async Task ValidationBehavior_calls_next_when_valid()
    {
        var behavior = new ValidationBehavior<Ping, string>([new PingValidator(true, "")]);

        var result = await behavior.Handle(new Ping(), () => Task.FromResult("ok"), default);

        result.Should().Be("ok");
    }

    [Fact]
    public async Task ValidationBehavior_turns_failures_into_a_validation_error_and_skips_next()
    {
        var called = false;
        var behavior = new ValidationBehavior<Ping, string>([new PingValidator(false, "bad one"), new PingValidator(false, "bad two")]);

        var act = () => behavior.Handle(new Ping(), () => { called = true; return Task.FromResult("ok"); }, default);

        var ex = (await act.Should().ThrowAsync<DomainException>()).Which;
        ex.Code.Should().Be(DomainErrorCode.Validation);
        ex.Message.Should().Contain("bad one");
        called.Should().BeFalse();
    }

    [Fact]
    public async Task ValidationBehavior_without_validators_passes_through()
    {
        var behavior = new ValidationBehavior<Ping, string>([]);
        (await behavior.Handle(new Ping(), () => Task.FromResult("ok"), default)).Should().Be("ok");
    }

    [Fact]
    public void AddApplication_registers_validators_behavior_and_handlers()
    {
        var services = new ServiceCollection().AddApplication();

        services.Should().Contain(d => d.ServiceType == typeof(IValidator<CreateStockItemCommand>));
        services.Should().Contain(d => d.ServiceType == typeof(StockUsageInspector));
        services.Should().Contain(d => d.ServiceType == typeof(IPipelineBehavior<,>));
        services.Should().Contain(d => d.ServiceType == typeof(IRequestHandler<GetStocksQuery, IReadOnlyList<StockItemDto>>));
    }

    [Theory]
    [InlineData("", "kg", 1, 0, 5, false)]
    [InlineData("Flour", "", 1, 0, 5, false)]
    [InlineData("Flour", "kg", -1, 0, 5, false)]
    [InlineData("Flour", "kg", 1, -1, 5, false)]
    [InlineData("Flour", "kg", 1, 5, 5, false)]
    [InlineData("Flour", "kg", 0, 0, 5, true)]
    public void Stock_item_validators(string name, string unit, int qty, int min, int max, bool valid)
    {
        new CreateStockItemValidator().Validate(new CreateStockItemCommand(Manager, name, unit, qty, min, max)).IsValid.Should().Be(valid);
        new UpdateStockItemValidator().Validate(new UpdateStockItemCommand(Manager, Guid.NewGuid(), name, unit, qty, min, max)).IsValid.Should().Be(valid);
    }

    [Fact]
    public void Stock_item_validators_cap_name_and_unit_length()
    {
        new CreateStockItemValidator().Validate(new CreateStockItemCommand(Manager, new string('a', 201), "kg", 1, 0, 5)).IsValid.Should().BeFalse();
        new CreateStockItemValidator().Validate(new CreateStockItemCommand(Manager, "a", new string('u', 21), 1, 0, 5)).IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("in", "ok", true)]
    [InlineData("OUT", "ok", true)]
    [InlineData("Adjustment", "ok", true)]
    [InlineData("MOVE", "ok", false)]
    [InlineData(null, "ok", false)]
    [InlineData("IN", "", false)]
    public void Movement_validator(string? type, string reason, bool valid)
    {
        var cmd = new RegisterMovementCommand(Manager, Guid.NewGuid(), type!, 1, reason);
        new RegisterMovementValidator().Validate(cmd).IsValid.Should().Be(valid);
    }

    [Fact]
    public void Movement_validator_rejects_empty_id_and_long_reason()
    {
        new RegisterMovementValidator().Validate(new RegisterMovementCommand(Manager, Guid.Empty, "IN", 1, "r")).IsValid.Should().BeFalse();
        new RegisterMovementValidator().Validate(new RegisterMovementCommand(Manager, Guid.NewGuid(), "IN", 1, new string('r', 501))).IsValid.Should().BeFalse();
    }

    [Fact]
    public void Replenishment_validators()
    {
        new CreateReplenishmentRequestValidator().Validate(new CreateReplenishmentRequestCommand(Manager, Guid.NewGuid(), 1)).IsValid.Should().BeTrue();
        new CreateReplenishmentRequestValidator().Validate(new CreateReplenishmentRequestCommand(Manager, Guid.Empty, 1)).IsValid.Should().BeFalse();
        new CreateReplenishmentRequestValidator().Validate(new CreateReplenishmentRequestCommand(Manager, Guid.NewGuid(), 0)).IsValid.Should().BeFalse();

        new UpdateReplenishmentStatusValidator().Validate(new UpdateReplenishmentStatusCommand(Admin, Guid.NewGuid(), "approved")).IsValid.Should().BeTrue();
        new UpdateReplenishmentStatusValidator().Validate(new UpdateReplenishmentStatusCommand(Admin, Guid.NewGuid(), "nope")).IsValid.Should().BeFalse();
        new UpdateReplenishmentStatusValidator().Validate(new UpdateReplenishmentStatusCommand(Admin, Guid.Empty, "approved")).IsValid.Should().BeFalse();
    }

    [Fact]
    public void Order_validators()
    {
        var order = Guid.NewGuid();
        var badLines = new[] { new ConsumptionLine(Guid.Empty, 0) };

        new CheckAvailabilityValidator().Validate(new CheckAvailabilityQuery(TenantId, OneLine)).IsValid.Should().BeTrue();
        new CheckAvailabilityValidator().Validate(new CheckAvailabilityQuery(Guid.Empty, OneLine)).IsValid.Should().BeFalse();
        new CheckAvailabilityValidator().Validate(new CheckAvailabilityQuery(TenantId, [])).IsValid.Should().BeFalse();
        new CheckAvailabilityValidator().Validate(new CheckAvailabilityQuery(TenantId, badLines)).IsValid.Should().BeFalse();

        new ConsumeOrderValidator().Validate(new ConsumeOrderCommand(order, TenantId, OneLine)).IsValid.Should().BeTrue();
        new ConsumeOrderValidator().Validate(new ConsumeOrderCommand(Guid.Empty, TenantId, OneLine)).IsValid.Should().BeFalse();
        new ConsumeOrderValidator().Validate(new ConsumeOrderCommand(order, Guid.Empty, OneLine)).IsValid.Should().BeFalse();
        new ConsumeOrderValidator().Validate(new ConsumeOrderCommand(order, TenantId, [])).IsValid.Should().BeFalse();
        new ConsumeOrderValidator().Validate(new ConsumeOrderCommand(order, TenantId, badLines)).IsValid.Should().BeFalse();

        new RestoreOrderValidator().Validate(new RestoreOrderCommand(order, TenantId)).IsValid.Should().BeTrue();
        new RestoreOrderValidator().Validate(new RestoreOrderCommand(Guid.Empty, TenantId)).IsValid.Should().BeFalse();
        new RestoreOrderValidator().Validate(new RestoreOrderCommand(order, Guid.Empty)).IsValid.Should().BeFalse();
    }
}
