namespace CatalogService.Replication;

public sealed record CatalogRow(int Id, string Title, string Topic, long Quantity, double Price);
public sealed record BookState(int Id, long Quantity, double Price);
public sealed record WriteAttempt(Guid SessionId, long Sequence, Guid OperationId);
public sealed record WriteCompletion(WriteAttempt Attempt, BookState? Book);
internal sealed record PendingWrite(int BookId, Guid OperationId);
