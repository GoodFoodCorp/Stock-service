using Microsoft.EntityFrameworkCore;
using Npgsql;
using Stock.Infrastructure.Persistence;

namespace Stock.Infrastructure.Tests.Integration;

/// <summary>Marks a test that needs a real PostgreSQL. It is skipped (not failed)
/// when <c>TEST_DATABASE_URL</c> is absent, so a plain <c>dotnet test</c> keeps working;
/// CI runs them with <c>--filter Category=Integration</c>.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class IntegrationFactAttribute : FactAttribute
{
    public IntegrationFactAttribute()
    {
        if (TestDatabase.ServerConnectionString is null)
        {
            Skip = $"{TestDatabase.EnvVar} is not set (real PostgreSQL required).";
        }
    }
}

/// <summary>A disposable PostgreSQL database created on the server pointed to by
/// <c>TEST_DATABASE_URL</c> (Go-style URL), migrated with the production migrator
/// and dropped at the end. Every test class gets its own database, so runs are
/// independent and re-runnable.</summary>
public sealed class TestDatabase : IAsyncLifetime
{
    public const string EnvVar = "TEST_DATABASE_URL";

    private string? _databaseName;

    public TestDatabase()
        : this(migrate: true)
    {
    }

    private TestDatabase(bool migrate) => Migrate = migrate;

    private bool Migrate { get; }

    /// <summary>Connection string of the server's maintenance database; null when the env var is absent.</summary>
    public static string? ServerConnectionString { get; } = FromUrl(Environment.GetEnvironmentVariable(EnvVar));

    /// <summary>Connection string of this disposable database.</summary>
    public string ConnectionString { get; private set; } = string.Empty;

    /// <summary>A database with no schema at all (to test migrations themselves).</summary>
    public static async Task<TestDatabase> CreateUnmigratedAsync()
    {
        var db = new TestDatabase(migrate: false);
        await db.InitializeAsync();
        return db;
    }

    /// <summary>Converts <c>postgres://user:pass@host:5432/db?sslmode=disable</c> to an Npgsql connection string.</summary>
    public static string? FromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var uri = new Uri(url);
        var userInfo = uri.UserInfo.Split(':', 2);
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.Port > 0 ? uri.Port : 5432,
            Database = uri.AbsolutePath.Trim('/'),
            Username = Uri.UnescapeDataString(userInfo[0]),
            Password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : null,
        };
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        if (Enum.TryParse<SslMode>(query["sslmode"], ignoreCase: true, out var ssl))
        {
            builder.SslMode = ssl;
        }

        return builder.ConnectionString;
    }

    public async Task InitializeAsync()
    {
        if (ServerConnectionString is null)
        {
            return; // tests are skipped
        }

        _databaseName = $"stock_it_{Guid.NewGuid():N}";
        await ExecuteOnServerAsync($"CREATE DATABASE \"{_databaseName}\"");
        ConnectionString = new NpgsqlConnectionStringBuilder(ServerConnectionString)
        {
            Database = _databaseName,
            Pooling = false,
        }.ConnectionString;

        if (Migrate)
        {
            await using var db = NewContext();
            await LockedMigrator.MigrateAsync(db);
        }
    }

    public async Task DisposeAsync()
    {
        if (_databaseName is not null)
        {
            await ExecuteOnServerAsync($"DROP DATABASE IF EXISTS \"{_databaseName}\" WITH (FORCE)");
        }
    }

    /// <summary>A fresh context (own connection), i.e. one "request" worth of unit of work.</summary>
    public StockDbContext NewContext() =>
        new(new DbContextOptionsBuilder<StockDbContext>().UseNpgsql(ConnectionString).Options);

    /// <summary>Runs a scalar SQL query on this database.</summary>
    public async Task<T> ScalarAsync<T>(string sql, params NpgsqlParameter[] parameters)
    {
        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddRange(parameters);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteOnServerAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(
            new NpgsqlConnectionStringBuilder(ServerConnectionString) { Pooling = false }.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }
}
