using Microsoft.Data.Sqlite;
using OrderService.Models;

namespace OrderService.Data;

public partial class OrderDatabase
{
    private static async Task InitializeReplicaAsync(SqliteConnection connection, string role)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS OrderReplica (
                Singleton INTEGER PRIMARY KEY CHECK (Singleton = 1),
                Role TEXT NOT NULL
            );
            INSERT OR IGNORE INTO OrderReplica VALUES (1, $role);
            SELECT Role FROM OrderReplica WHERE Singleton = 1;
            """;
        command.Parameters.AddWithValue("$role", role);
        if (await command.ExecuteScalarAsync() is not string owner || owner != role)
            throw new InvalidOperationException("The SQLite file belongs to the other Order replica role.");
    }

    internal async Task<List<OrderRecord>> ReadSnapshotAsync()
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, BookId, Title, Price, Status, CreatedAt FROM Orders ORDER BY Id;";
        await using var reader = await command.ExecuteReaderAsync();
        var orders = new List<OrderRecord>();
        while (await reader.ReadAsync())
            orders.Add(ReadOrder(reader));
        return orders;
    }

    internal async Task ApplySnapshotAsync(IReadOnlyList<OrderRecord> orders)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM Orders;";
        await command.ExecuteNonQueryAsync();

        foreach (var order in orders)
            await InsertReplicaOrderAsync(command, order);
        await transaction.CommitAsync();
    }

    internal async Task<bool> ApplyRecordAsync(OrderRecord order)
    {
        if (order.Status is not ("Pending" or "Completed" or "Rejected"))
            return false;

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT Id, BookId, Title, Price, Status, CreatedAt FROM Orders WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", order.Id);
        OrderRecord? existing;
        await using (var reader = await command.ExecuteReaderAsync())
            existing = await reader.ReadAsync() ? ReadOrder(reader) : null;

        if (existing is null)
        {
            if (order.Status != "Pending")
                return false;
            await InsertReplicaOrderAsync(command, order);
        }
        else
        {
            if ((existing with { Status = order.Status }) != order)
                return false;
            // Replays can acknowledge a record, but only Pending can advance to a final status.
            if (existing.Status == order.Status || order.Status == "Pending")
                return true;
            if (existing.Status != "Pending")
                return false;

            command.CommandText = "UPDATE Orders SET Status = $status WHERE Id = $id;";
            command.Parameters.AddWithValue("$status", order.Status);
            await command.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
        return true;
    }

    private static OrderRecord ReadOrder(SqliteDataReader reader) =>
        new(reader.GetInt64(0), reader.GetInt32(1), reader.GetString(2), reader.GetDouble(3),
            reader.GetString(4), reader.GetString(5));

    private static async Task InsertReplicaOrderAsync(SqliteCommand command, OrderRecord order)
    {
        command.CommandText = """
            INSERT INTO Orders (Id, BookId, Title, Price, Status, CreatedAt)
            VALUES ($id, $bookId, $title, $price, $status, $createdAt);
            """;
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$id", order.Id);
        command.Parameters.AddWithValue("$bookId", order.BookId);
        command.Parameters.AddWithValue("$title", order.Title);
        command.Parameters.AddWithValue("$price", order.Price);
        command.Parameters.AddWithValue("$status", order.Status);
        command.Parameters.AddWithValue("$createdAt", order.CreatedAt);
        await command.ExecuteNonQueryAsync();
    }
}
