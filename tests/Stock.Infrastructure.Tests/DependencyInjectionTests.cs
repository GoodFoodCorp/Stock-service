using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Stock.Application.Stocks;
using Stock.Domain.Repositories;
using Stock.Infrastructure.Clients;
using Stock.Infrastructure.Persistence;

namespace Stock.Infrastructure.Tests;

public class DependencyInjectionTests
{
    private static IConfiguration Config(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    [Fact]
    public void Missing_connection_string_is_rejected()
    {
        var act = () => new ServiceCollection().AddInfrastructure(Config([]));

        act.Should().Throw<InvalidOperationException>().WithMessage("*StockDb*");
    }

    [Fact]
    public void Registers_repositories_unit_of_work_and_menu_client()
    {
        var services = new ServiceCollection().AddInfrastructure(Config(new()
        {
            ["ConnectionStrings:StockDb"] = "Host=localhost;Database=x;Username=u;Password=p",
            ["MENU_SERVICE_URL"] = "http://menu.test:9000",
            ["SERVICE_API_KEY"] = "k",
        }));
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<IStockItemRepository>().Should().BeOfType<StockItemRepository>();
        scope.ServiceProvider.GetRequiredService<IReplenishmentRequestRepository>().Should().BeOfType<ReplenishmentRequestRepository>();
        scope.ServiceProvider.GetRequiredService<IOrderConsumptionRepository>().Should().BeOfType<OrderConsumptionRepository>();
        scope.ServiceProvider.GetRequiredService<IUnitOfWork>().Should().BeOfType<UnitOfWork>();
        scope.ServiceProvider.GetRequiredService<IRecipeUsageClient>().Should().BeOfType<MenuRecipeUsageClient>();
    }

    [Fact]
    public void The_database_connection_never_probes_gss_encryption()
    {
        using var provider = new ServiceCollection().AddInfrastructure(Config(new()
        {
            ["ConnectionStrings:StockDb"] = "Host=localhost;Database=x;Username=u;Password=p",
        })).BuildServiceProvider();
        using var scope = provider.CreateScope();

        var connectionString = scope.ServiceProvider.GetRequiredService<StockDbContext>().Database.GetConnectionString();

        new NpgsqlConnectionStringBuilder(connectionString).GssEncryptionMode.Should().Be(GssEncryptionMode.Disable);
    }

    [Fact]
    public void Menu_client_uses_defaults_when_not_configured()
    {
        var services = new ServiceCollection().AddInfrastructure(Config(new()
        {
            ["ConnectionStrings:StockDb"] = "Host=localhost;Database=x;Username=u;Password=p",
        }));
        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IServiceScopeFactory>().CreateScope().ServiceProvider
            .GetRequiredService<IRecipeUsageClient>().Should().NotBeNull();
    }
}
