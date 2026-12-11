using CatalogService.Replication;
using Microsoft.Data.Sqlite;

namespace CatalogService.Data;

public partial class CatalogDatabase
{
    private readonly string _connectionString;
    private readonly CatalogReplicaOptions _replica;
    public CatalogDatabase(IWebHostEnvironment environment, CatalogReplicaOptions replica)
    {
        _replica = replica;
        // Compose mounts this directory on Catalog's own data volume.
        var databasePath = Path.GetFullPath(replica.DatabasePath ?? "Data/catalog.db", environment.ContentRootPath);
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);

        _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString();

    }

    public async Task InitializeAsync()
    {
        await using var connection = new SqliteConnection(_connectionString);

        await connection.OpenAsync();

        if (_replica.Enabled)
            await InitializeReplicaAsync(connection, _replica);

        var createTableCommand = connection.CreateCommand();

        createTableCommand.CommandText = """
            CREATE TABLE IF NOT EXISTS Books (
                Id INTEGER PRIMARY KEY,
                Title TEXT NOT NULL,
                Topic TEXT NOT NULL,
                Quantity INTEGER NOT NULL CHECK (Quantity >= 0),
                Price REAL NOT NULL CHECK (Price >= 0)
            );
            """;

        await createTableCommand.ExecuteNonQueryAsync();

        if (_replica.IsSecondary)
            return; // Only the primary snapshot initializes readable secondary data.

        // Seed missing IDs while preserving existing prices and stock on restart.
        var seedCommand = connection.CreateCommand();

        seedCommand.CommandText = """
            INSERT OR IGNORE INTO Books
                (Id, Title, Topic, Quantity, Price)
            VALUES
                (1, 'How to get a good grade in DOS in 40 minutes a day',
                    'distributed systems', 10, 40),

                (2, 'RPCs for Noobs',
                    'distributed systems', 5, 50),

                (3, 'Xen and the Art of Surviving Undergraduate School',
                    'undergraduate school', 10, 60),

                (4, 'Cooking for the Impatient Undergrad',
                    'undergraduate school', 10, 45),

                (5, 'How to finish Project 3 on time',
                    'distributed systems', 10, 45),

                (6, 'Why theory classes are so hard',
                    'undergraduate school', 10, 50),

                (7, 'Spring in the Pioneer Valley',
                    'undergraduate school', 10, 35);
            """;

        await seedCommand.ExecuteNonQueryAsync();
    }

    public SqliteConnection CreateConnection()
    {
        return new SqliteConnection(_connectionString);
    }
}
