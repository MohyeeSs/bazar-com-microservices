using CatalogService.Replication;
using Microsoft.Data.Sqlite;

namespace CatalogService.Data;

public partial class CatalogDatabase
{
    private static async Task InitializeReplicaAsync(SqliteConnection connection, CatalogReplicaOptions replica)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS CatalogReplica (
                Singleton INTEGER PRIMARY KEY CHECK (Singleton = 1),
                ReplicaId TEXT NOT NULL,
                Role TEXT NOT NULL
            );
            INSERT OR IGNORE INTO CatalogReplica VALUES (1, $replica, $role);
            CREATE TABLE IF NOT EXISTS PendingCatalogWrite (
                Singleton INTEGER PRIMARY KEY CHECK (Singleton = 1),
                BookId INTEGER NOT NULL,
                OperationId TEXT NOT NULL
            );
            SELECT COUNT(*) FROM CatalogReplica WHERE ReplicaId = $replica AND Role = $role;
            """;
        command.Parameters.AddWithValue("$replica", replica.ReplicaId);
        command.Parameters.AddWithValue("$role", replica.Role.ToString());
        if (Convert.ToInt64(await command.ExecuteScalarAsync()) != 1)
            throw new InvalidOperationException("The SQLite file belongs to a different Catalog replica.");
    }

    internal async Task<PendingWrite?> ReadPendingWriteAsync()
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT BookId, OperationId FROM PendingCatalogWrite WHERE Singleton = 1;";
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? new(reader.GetInt32(0), reader.GetGuid(1)) : null;
    }

    internal async Task RecordPendingWriteAsync(PendingWrite pending)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO PendingCatalogWrite VALUES (1, $book, $operation)
            ON CONFLICT (Singleton) DO UPDATE SET OperationId = excluded.OperationId
            WHERE BookId = excluded.BookId AND OperationId = excluded.OperationId COLLATE NOCASE;
            """;
        command.Parameters.AddWithValue("$book", pending.BookId);
        command.Parameters.AddWithValue("$operation", pending.OperationId);
        if (await command.ExecuteNonQueryAsync() == 0)
            throw new InvalidOperationException("A different Catalog operation is already pending.");
    }

    internal async Task ClearPendingWriteAsync()
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM PendingCatalogWrite WHERE Singleton = 1;";
        await command.ExecuteNonQueryAsync();
    }

    internal async Task<List<CatalogRow>> ReadSnapshotAsync()
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, Title, Topic, Quantity, Price FROM Books ORDER BY Id;";
        await using var reader = await command.ExecuteReaderAsync();
        var books = new List<CatalogRow>();
        while (await reader.ReadAsync())
            books.Add(new(reader.GetInt32(0), reader.GetString(1), reader.GetString(2),
                reader.GetInt64(3), reader.GetDouble(4)));
        return books;
    }

    internal async Task ApplySnapshotAsync(IReadOnlyList<CatalogRow> books)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync();
        await using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM Books;";
        await command.ExecuteNonQueryAsync();
        command.CommandText = "INSERT INTO Books (Id, Title, Topic, Quantity, Price) VALUES ($id, $title, $topic, $qty, $price);";
        foreach (var book in books)
        {
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$id", book.Id);
            command.Parameters.AddWithValue("$title", book.Title);
            command.Parameters.AddWithValue("$topic", book.Topic);
            command.Parameters.AddWithValue("$qty", book.Quantity);
            command.Parameters.AddWithValue("$price", book.Price);
            await command.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
    }

    internal async Task ApplyBookStateAsync(BookState book)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync();
        await using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE Books SET Quantity = $qty, Price = $price WHERE Id = $id;";
        command.Parameters.AddWithValue("$qty", book.Quantity);
        command.Parameters.AddWithValue("$price", book.Price);
        command.Parameters.AddWithValue("$id", book.Id);
        if (await command.ExecuteNonQueryAsync() != 1)
            throw new InvalidOperationException("The replicated book is missing from the secondary snapshot.");
        await transaction.CommitAsync();
    }
}
