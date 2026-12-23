using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Stock.Infrastructure.Persistence;

namespace Stock.Infrastructure.Tests.Integration;

[Trait("Category", "Integration")]
public class MigrationIntegrationTests(TestDatabase migrated) : IClassFixture<TestDatabase>
{
    private static readonly string[] ExpectedTables =
        ["stock_items", "stock_movements", "replenishment_requests", "order_consumptions", "order_consumption_lines"];

    [IntegrationFact]
    public async Task Migrations_build_the_expected_schema_and_are_idempotent()
    {
        var database = await TestDatabase.CreateUnmigratedAsync();
        try
        {
            await using (var db = database.NewContext())
            {
                (await db.Database.GetPendingMigrationsAsync()).Should().NotBeEmpty();
                await LockedMigrator.MigrateAsync(db);
            }

            await AssertSchemaAsync(database);
        }
        finally
        {
            await database.DisposeAsync();
        }
    }

    private static async Task AssertSchemaAsync(TestDatabase database)
    {

        await using var check = database.NewContext();
        (await check.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        await LockedMigrator.MigrateAsync(check); // second run is a no-op

        var tables = await check.Database
            .SqlQueryRaw<string>("SELECT table_name AS \"Value\" FROM information_schema.tables WHERE table_schema = 'public'")
            .ToListAsync();
        tables.Should().Contain(ExpectedTables);

        var uniqueIndexes = await check.Database
            .SqlQueryRaw<string>("SELECT indexdef AS \"Value\" FROM pg_indexes WHERE tablename = 'stock_items' AND indexdef LIKE 'CREATE UNIQUE%'")
            .ToListAsync();
        uniqueIndexes.Should().Contain(d => d.Contains("TenantId") && d.Contains("Name"));
    }

    [IntegrationFact]
    public async Task Model_matches_the_migrations_so_queries_run_on_every_table()
    {
        var database = migrated;
        await using var db = database.NewContext();

        (await db.StockItems.CountAsync()).Should().Be(0);
        (await db.StockMovements.CountAsync()).Should().Be(0);
        (await db.ReplenishmentRequests.CountAsync()).Should().Be(0);
        (await db.OrderConsumptions.Include(c => c.Lines).CountAsync()).Should().Be(0);
        db.Database.GetMigrations().Count().Should()
            .Be(await database.ScalarAsync<int>("SELECT count(*)::int FROM \"__EFMigrationsHistory\""));
    }

    [IntegrationFact]
    public async Task Replicas_starting_together_can_migrate_the_same_database()
    {
        var database = await TestDatabase.CreateUnmigratedAsync();
        try
        {
            var runs = Enumerable.Range(0, 4).Select(async _ =>
            {
                await using var db = database.NewContext();
                await LockedMigrator.MigrateAsync(db);
            });
            await Task.WhenAll(runs);

            await using var check = database.NewContext();
            (await check.Database.GetPendingMigrationsAsync()).Should().BeEmpty();
        }
        finally
        {
            await database.DisposeAsync();
        }
    }
}
