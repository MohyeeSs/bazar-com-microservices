namespace OrderService.Models;

public sealed record OrderRecord(long Id, int BookId, string Title, double Price, string Status, string CreatedAt);
