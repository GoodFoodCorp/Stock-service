using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Stock.Domain.Entities;
using Stock.Domain.Errors;
using Stock.Infrastructure.Persistence;

namespace Stock.Infrastructure.Tests;

public class UnitOfWorkTests
{
    private sealed class ThrowingInterceptor(Func<Exception> factory) : SaveChangesInterceptor
    {
        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) =>
            throw factory();

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            throw factory();
    }

    private static StockDbContext ContextThrowing(Func<Exception> factory) =>
        new(new DbContextOptionsBuilder<StockDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .AddInterceptors(new ThrowingInterceptor(factory))
            .Options);

    [Fact]
    public async Task Save_persists_changes()
    {
        await using var db = new StockDbContext(new DbContextOptionsBuilder<StockDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.StockItems.Add(new StockItem(Guid.NewGuid(), "A", "kg", 1, 0, 5));

        await new UnitOfWork(db).SaveChangesAsync();

        (await db.StockItems.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task Concurrency_failure_becomes_a_conflict()
    {
        await using var db = ContextThrowing(() => new DbUpdateConcurrencyException("boom"));

        var act = () => new UnitOfWork(db).SaveChangesAsync();

        var ex = (await act.Should().ThrowAsync<DomainException>()).Which;
        ex.Code.Should().Be(DomainErrorCode.Conflict);
        ex.Message.Should().Contain("modified concurrently");
    }

    [Fact]
    public async Task Unique_violation_becomes_a_conflict()
    {
        var pg = new PostgresException("dup", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation);
        await using var db = ContextThrowing(() => new DbUpdateException("dup", pg));

        var act = () => new UnitOfWork(db).SaveChangesAsync();

        var ex = (await act.Should().ThrowAsync<DomainException>()).Which;
        ex.Code.Should().Be(DomainErrorCode.Conflict);
        ex.Message.Should().Contain("concurrent request");
    }

    [Fact]
    public async Task Other_database_errors_are_not_swallowed()
    {
        var pg = new PostgresException("fk", "ERROR", "ERROR", PostgresErrorCodes.ForeignKeyViolation);
        await using var db = ContextThrowing(() => new DbUpdateException("fk", pg));

        var act = () => new UnitOfWork(db).SaveChangesAsync();

        await act.Should().ThrowAsync<DbUpdateException>();
    }
}
