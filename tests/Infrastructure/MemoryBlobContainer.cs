using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace SchoolHelpdesk.Tests.Infrastructure;

internal sealed class MemoryBlobContainer(string name) : BlobContainerClient
{
  public Dictionary<string, BinaryData> Blobs { get; } = [with(StringComparer.Ordinal)];
  public override Uri Uri { get; } = new($"https://schooltest.blob.invalid/{name}");
  public Action<string> BeforeUpload { get; set; }
  public override BlobClient GetBlobClient(string blobName) => new MemoryBlob(Blobs, blobName, BeforeUpload);

  private sealed class MemoryBlob(Dictionary<string, BinaryData> blobs, string name, Action<string> beforeUpload) : BlobClient
  {
    private BinaryData Content => blobs.TryGetValue(name, out var data) ? data : throw new RequestFailedException(404, $"Missing blob {name}");

    public override Task<Response<BlobDownloadResult>> DownloadContentAsync() =>
      Task.FromResult(Response.FromValue(BlobsModelFactory.BlobDownloadResult(content: Content), new StorageResponse(200)));

    public override Task<Stream> OpenReadAsync(long position, int? bufferSize, BlobRequestConditions conditions, CancellationToken cancellationToken)
    {
      var stream = Content.ToStream();
      stream.Position = position;
      return Task.FromResult(stream);
    }

    public override Task<Response<BlobContentInfo>> UploadAsync(BinaryData content) => UploadAsync(content, false, default);

    public override Task<Response<BlobContentInfo>> UploadAsync(BinaryData content, bool overwrite, CancellationToken cancellationToken)
    {
      if (!overwrite && blobs.ContainsKey(name)) throw new RequestFailedException(409, $"Blob {name} already exists");
      beforeUpload?.Invoke(name);
      blobs[name] = content;
      return Task.FromResult(Response.FromValue(BlobsModelFactory.BlobContentInfo(), new StorageResponse(201)));
    }

    public override async Task<Response<BlobContentInfo>> UploadAsync(Stream content, bool overwrite, CancellationToken cancellationToken) =>
      await UploadAsync(await BinaryData.FromStreamAsync(content, cancellationToken), overwrite, cancellationToken);
  }
}
