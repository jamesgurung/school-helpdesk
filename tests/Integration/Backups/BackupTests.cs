using System.IO.Compression;
using Azure.Data.Tables;
using SchoolHelpdesk.Tests.Infrastructure;

namespace SchoolHelpdesk.Tests.Integration.Backups;

[Collection("School state")]
[Trait("Category", "Integration")]
[Trait("Infrastructure", "InProcess")]
[Trait("Feature", "Backups")]
public class BackupTests
{
  private readonly BackupStorage storage = new();

  [Fact]
  public async Task CreateBackup_EmptyAccount_CreatesBlobAndTableDirectories()
  {
    var path = await BackupService.CreateBackupAsync(TestContext.Current.CancellationToken);
    try
    {
      using var zip = ZipFile.OpenRead(path);
      Assert.Equal(["blobs/", "tables/"], zip.Entries.Select(entry => entry.FullName));
    }
    finally
    {
      File.Delete(path);
    }
  }

  [Fact]
  public async Task CreateBackup_ConfigAndAttachments_PreservesContentsAndExcludesDataProtectionKeys()
  {
    storage.Blobs["config"] = new() { ["keys.xml"] = [1], ["template.txt"] = "template"u8.ToArray() };
    storage.Blobs["attachments"] = new() { ["class../notes.txt"] = [0, 255, 14] };

    var path = await BackupService.CreateBackupAsync(TestContext.Current.CancellationToken);
    try
    {
      using var zip = ZipFile.OpenRead(path);
      Assert.Equal(["blobs/", "blobs/attachments/", "blobs/attachments/class%2E%2E%2Fnotes.txt",
        "blobs/config/", "blobs/config/template.txt", "tables/"], zip.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal));
      using var reader = new StreamReader(zip.GetEntry("blobs/config/template.txt").Open());
      Assert.Equal("template", await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
      using var attachment = zip.GetEntry("blobs/attachments/class%2E%2E%2Fnotes.txt").Open();
      using var copy = new MemoryStream();
      await attachment.CopyToAsync(copy, TestContext.Current.CancellationToken);
      Assert.Equal(new byte[] { 0, 255, 14 }, copy.ToArray());
    }
    finally
    {
      File.Delete(path);
    }
  }

  [Fact]
  public async Task CreateBackup_SparseTable_ExportsTypedColumnsAndEscapedValues()
  {
    storage.Tables["tickets"] =
    [
      new TableEntity("staff", "000001")
      {
        Timestamp = new DateTimeOffset(2025, 1, 6, 11, 0, 0, TimeSpan.FromHours(1)),
        ["Name"] = "A, B", ["Count"] = 3, ["odata.etag"] = "internal"
      },
      new TableEntity("staff", "000002") { ["Photo"] = new byte[] { 0, 255 }, ["Name"] = "Other" }
    ];

    storage.Tables["metadata"] =
    [
      new TableEntity("staff", "details")
      {
        ["Active"] = true, ["Count"] = 4294967296L, ["Id"] = Guid.Empty, ["Ratio"] = 0.125,
        ["Start"] = new DateTime(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc),
        ["Updated"] = new DateTimeOffset(2025, 1, 1, 12, 0, 0, TimeSpan.FromHours(-2))
      }
    ];

    var path = await BackupService.CreateBackupAsync(TestContext.Current.CancellationToken);
    try
    {
      using var zip = ZipFile.OpenRead(path);
      using var metadata = new StreamReader(zip.GetEntry("tables/metadata.csv").Open());
      Assert.Equal("PartitionKey,RowKey,Timestamp,Active,Active@type,Count,Count@type,Id,Id@type,Ratio,Ratio@type,Start,Start@type,Updated,Updated@type",
        await metadata.ReadLineAsync(TestContext.Current.CancellationToken));
      Assert.Equal("staff,details,,True,Boolean,4294967296,Int64,00000000-0000-0000-0000-000000000000,Guid,0.125,Double," +
        "2025-01-01T12:00:00.0000000Z,DateTime,2025-01-01T14:00:00.0000000+00:00,DateTime",
        await metadata.ReadLineAsync(TestContext.Current.CancellationToken));
      using var reader = new StreamReader(zip.GetEntry("tables/tickets.csv").Open());
      var rows = (await reader.ReadToEndAsync(TestContext.Current.CancellationToken)).ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
      Assert.Equal([
        "PartitionKey,RowKey,Timestamp,Count,Count@type,Name,Name@type,Photo,Photo@type",
        "staff,000001,2025-01-06T10:00:00.0000000+00:00,3,Int32,\"A, B\",String,,Binary",
        "staff,000002,,,,Other,,AP8=,"
      ], rows);
    }
    finally
    {
      File.Delete(path);
    }
  }

  [Fact]
  public async Task CreateBackup_AlreadyCancelled_PropagatesCancellation()
  {
    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BackupService.CreateBackupAsync(cancelled.Token));
  }
}
