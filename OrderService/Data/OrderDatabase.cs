
using Microsoft.Data.Sqlite;
using OrderService.Models;
using OrderService.Replication;

namespace OrderService.Data;

public partial class OrderDatabase
{
    private readonly string _connectionString;
    private readonly OrderReplicaOptions _replica;

    public OrderDatabase(IWebHostEnvironment environment, OrderReplicaOptions replica)
    {
        _replica = replica;
        // Each replica owns its SQLite file. Standalone keeps the existing Compose volume path.
        var path = Path.GetFullPath(replica.DatabasePath ?? "Data/orders.db", environment.ContentRootPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path
        }.ToString();
    }

    public async Task InitializeAsync()
    {
        // Initialization keeps existing orders across process and container restarts.
        await using var connection = new SqliteConnection(_connectionString);

        await connection.OpenAsync();

        if (_replica.Enabled)
            await InitializeReplicaAsync(connection, _replica.Role);

        var command = connection.CreateCommand();

        command.CommandText = """
            CREATE TABLE IF NOT EXISTS Orders (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                BookId INTEGER NOT NULL,
                Title TEXT NOT NULL,
                Price REAL NOT NULL,
                Status TEXT NOT NULL,
                CreatedAt TEXT NOT NULL
            );
            """;

        await command.ExecuteNonQueryAsync();
    }

    public async Task<OrderRecord> CreatePendingAsync(
        int bookId, string title, double price)
    {
        await using var connection = new SqliteConnection(_connectionString);

        await connection.OpenAsync();

        var command = connection.CreateCommand();

        command.CommandText = """
            INSERT INTO Orders
                (BookId, Title, Price, Status, CreatedAt)
            VALUES
                ($bookId, $title, $price, 'Pending', $date);
            """;

        command.Parameters.AddWithValue("$bookId", bookId);
        command.Parameters.AddWithValue("$title", title);
        command.Parameters.AddWithValue("$price", price);
        var createdAt = DateTime.UtcNow.ToString("O");
        command.Parameters.AddWithValue("$date", createdAt);

        await command.ExecuteNonQueryAsync();

        // This value belongs to the connection that inserted the row.
        command.CommandText = "SELECT last_insert_rowid();";
        command.Parameters.Clear();

        var id = Convert.ToInt64(await command.ExecuteScalarAsync());
        return new(id, bookId, title, price, "Pending", createdAt);
    }

    public async Task SetStatusAsync(long orderId, string status)
    {
        await using var connection = new SqliteConnection(_connectionString);

        await connection.OpenAsync();

        var command = connection.CreateCommand();

        command.CommandText = """
            UPDATE Orders
            SET Status = $status
            WHERE Id = $id;
            """;

        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$id", orderId);

        if (await command.ExecuteNonQueryAsync() != 1)
            throw new InvalidOperationException($"Order {orderId} was not found when saving status {status}.");
    }
}
