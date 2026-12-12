using System.Linq.Expressions;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;

namespace SchoolHelpdesk.Tests.Infrastructure;

internal sealed class MemoryTicketTable : TableClient
{
  private readonly Dictionary<(string Partition, string Row), TicketEntity> rows = [];
  private int version;
  public Action BeforeNextUpdate { get; set; }

  // The SDK returns detached entities. Mutating a fetched ticket must require an explicit write.
  private static TicketEntity Copy(TicketEntity ticket)
  {
    var copy = JsonSerializer.Deserialize<TicketEntity>(JsonSerializer.SerializeToUtf8Bytes(ticket));
    copy.SelfAssignedAtCreation = ticket.SelfAssignedAtCreation;
    copy.ETag = ticket.ETag;
    copy.Timestamp = ticket.Timestamp;
    return copy;
  }

  public Response Store(TicketEntity ticket)
  {
    var copy = Copy(ticket);
    copy.ETag = new ETag($"W/\"{++version}\"");
    rows[(copy.PartitionKey, copy.RowKey)] = copy;
    return new StorageResponse(204, copy.ETag);
  }

  public override Task<Response> AddEntityAsync<T>(T entity, CancellationToken cancellationToken)
  {
    if (rows.ContainsKey((entity.PartitionKey, entity.RowKey)))
      throw new RequestFailedException(409, "Entity already exists");
    return Task.FromResult(Store((TicketEntity)(object)entity));
  }

  public override Task<Response> UpdateEntityAsync<T>(T entity, ETag ifMatch, TableUpdateMode mode, CancellationToken cancellationToken)
  {
    var beforeUpdate = BeforeNextUpdate;
    BeforeNextUpdate = null;
    beforeUpdate?.Invoke();
    if (!rows.TryGetValue((entity.PartitionKey, entity.RowKey), out var row))
      throw new RequestFailedException(404, "Entity not found");
    if (ifMatch != ETag.All && ifMatch != row.ETag)
      throw new RequestFailedException(412, "Entity has changed");
    if (mode != TableUpdateMode.Replace)
      throw SchoolState.Unexpected("Ticket updates must replace the entity.");
    return Task.FromResult(Store((TicketEntity)(object)entity));
  }

  public override Task<Response> DeleteEntityAsync(string partitionKey, string rowKey, ETag ifMatch, CancellationToken cancellationToken)
  {
    rows.Remove((partitionKey, rowKey));
    return Task.FromResult<Response>(new StorageResponse(204));
  }

  public override Task<Response<T>> GetEntityAsync<T>(string partitionKey, string rowKey, IEnumerable<string> select, CancellationToken cancellationToken)
  {
    if (!rows.TryGetValue((partitionKey, rowKey), out var row))
      throw new RequestFailedException(404, "Entity not found");
    return Task.FromResult(Response.FromValue((T)(object)Copy(row), new StorageResponse(200, row.ETag)));
  }

  public override Task<NullableResponse<T>> GetEntityIfExistsAsync<T>(string partitionKey, string rowKey, IEnumerable<string> select, CancellationToken cancellationToken)
  {
    return Task.FromResult<NullableResponse<T>>(rows.TryGetValue((partitionKey, rowKey), out var row)
      ? Response.FromValue((T)(object)Copy(row), new StorageResponse(200, row.ETag))
      : new MissingEntity<T>());
  }

  public override AsyncPageable<T> QueryAsync<T>(string filter, int? maxPerPage, IEnumerable<string> select, CancellationToken cancellationToken)
  {
    if (filter is not null) throw SchoolState.Unexpected("Use the expression query overload for filtered tickets.");
    return QueryAsync<T>((Expression<Func<T, bool>>)null, maxPerPage, select, cancellationToken);
  }

  public override AsyncPageable<T> QueryAsync<T>(Expression<Func<T, bool>> filter, int? maxPerPage, IEnumerable<string> select, CancellationToken cancellationToken)
  {
    var entities = rows.Values.Select(row => typeof(T) == typeof(TableEntity)
      ? (T)(object)new TableEntity(row.PartitionKey, row.RowKey)
      : (T)(object)Copy(row));
    if (filter is not null) entities = entities.Where(filter.Compile());
    var page = Page<T>.FromValues([.. entities], null, new StorageResponse(200));
    return AsyncPageable<T>.FromPages([page]);
  }

  private sealed class MissingEntity<T> : NullableResponse<T>
  {
    public override bool HasValue => false;
    public override T Value => throw new InvalidOperationException("Entity not found");
    public override Response GetRawResponse() => new StorageResponse(404);
  }
}
