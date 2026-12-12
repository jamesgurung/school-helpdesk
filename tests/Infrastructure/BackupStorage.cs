using Azure;
using Azure.Data.Tables;
using Azure.Data.Tables.Models;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace SchoolHelpdesk.Tests.Infrastructure;

internal sealed class BackupStorage
{
  public Dictionary<string, Dictionary<string, byte[]>> Blobs { get; } = [];
  public Dictionary<string, List<TableEntity>> Tables { get; } = [];

  public BackupStorage()
  {
    StaticField.Set(typeof(BackupService), "blobServiceClient", new Containers(this));
    StaticField.Set(typeof(BackupService), "tableServiceClient", new TablesClient(this));
  }

  private static AsyncPageable<T> PageOf<T>(IEnumerable<T> items, CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    return AsyncPageable<T>.FromPages([Page<T>.FromValues([.. items], null, new StorageResponse(200))]);
  }

  private sealed class Containers(BackupStorage storage) : BlobServiceClient
  {
    public override AsyncPageable<BlobContainerItem> GetBlobContainersAsync(BlobContainerTraits traits,
      BlobContainerStates states, string prefix, CancellationToken cancellationToken) =>
      PageOf(storage.Blobs.Keys.Select(name => BlobsModelFactory.BlobContainerItem(name, null)), cancellationToken);

    public override BlobContainerClient GetBlobContainerClient(string blobContainerName) => new Container(storage.Blobs[blobContainerName]);
  }

  private sealed class Container(Dictionary<string, byte[]> blobs) : BlobContainerClient
  {
    public override AsyncPageable<BlobItem> GetBlobsAsync(GetBlobsOptions options, CancellationToken cancellationToken) =>
      PageOf(blobs.Keys.Select(name => BlobsModelFactory.BlobItem(name)), cancellationToken);

    public override BlobClient GetBlobClient(string blobName) => new Blob(blobs[blobName]);
  }

  private sealed class Blob(byte[] contents) : BlobClient
  {
    public override async Task<Response> DownloadToAsync(Stream destination, CancellationToken cancellationToken)
    {
      await destination.WriteAsync(contents, cancellationToken);
      return new StorageResponse(200);
    }
  }

  private sealed class TablesClient(BackupStorage storage) : TableServiceClient
  {
    public override AsyncPageable<TableItem> QueryAsync(string filter, int? maxPerPage, CancellationToken cancellationToken) =>
      PageOf(storage.Tables.Keys.Select(name => new TableItem(name)), cancellationToken);

    public override TableClient GetTableClient(string tableName) => new Table(storage.Tables[tableName]);
  }

  private sealed class Table(List<TableEntity> rows) : TableClient
  {
    public override AsyncPageable<T> QueryAsync<T>(string filter, int? maxPerPage, IEnumerable<string> select, CancellationToken cancellationToken) =>
      PageOf(rows.Cast<T>(), cancellationToken);
  }
}
