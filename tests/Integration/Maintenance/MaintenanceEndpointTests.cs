using System.IO.Compression;
using System.Net;
using SchoolHelpdesk.Tests.Infrastructure;
using static SchoolHelpdesk.Tests.Infrastructure.TicketScenario;

namespace SchoolHelpdesk.Tests.Integration.Maintenance;

[Collection("School state")]
[Trait("Category", "Integration")]
[Trait("Feature", "Maintenance")]
public class MaintenanceEndpointTests(AppFactory factory)
{
  private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
  private readonly TicketScenario scenario = new();

  [Theory]
  [InlineData("/backup")]
  [InlineData("/api/refresh")]
  [InlineData("/api/recalculatestats")]
  public async Task RunMaintenance_ManagerWithoutAdministratorRole_ReturnsForbidden(string path)
  {
    using var client = factory.SignedIn(Owner, AuthConstants.Manager);
    using var response = await client.GetAsync(path, Cancellation);
    Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
  }

  [Fact]
  public async Task Refresh_UpdatedTemplate_ReloadsConfiguration()
  {
    scenario.Storage.SetBlob("config", "template.txt", "Updated template\n{{BODY}}");
    using var client = factory.SignedIn(Owner, AuthConstants.Administrator);
    Assert.Equal("Refreshed config cache", await client.GetStringAsync("/api/refresh", Cancellation));
    Assert.Equal("Updated template\n{{BODY}}", School.Instance.TextEmailTemplate);
  }

  [Fact]
  public async Task RecalculateStats_ExistingConversation_UpdatesMetricsAndPreservesLastUpdated()
  {
    scenario.SeedTicket();
    await BlobService.CreateConversationAsync(1,
      new Message { Timestamp = Opened, Content = "When is the trip?" },
      new Message { Timestamp = Opened.AddMinutes(5), IsEmployee = true, IsPrivate = true, Content = "#assign Mr J Reed" },
      new Message { Timestamp = Opened.AddMinutes(20), IsEmployee = true, AuthorName = "Mr J Reed", Content = "Next Friday" });
    using var client = factory.SignedIn(Owner, AuthConstants.Administrator);

    Assert.Equal("Recalculated stats for all tickets", await client.GetStringAsync("/api/recalculatestats", Cancellation));
    var ticket = await TableService.GetTicketAsync(Owner, 1);
    Assert.Equal(1200, ticket.TimeToFirstResponse);
    Assert.Equal(900, ticket.AverageAssigneeResponseTime);
    Assert.Equal(Opened, ticket.LastUpdated);
  }

  [Fact]
  public async Task DownloadBackup_Administrator_ReturnsZipAttachment()
  {
    var storage = new BackupStorage();
    storage.Blobs["docs"] = new() { ["a.txt"] = "Backup content"u8.ToArray() };
    using var client = factory.SignedIn(Owner, AuthConstants.Administrator);

    using var response = await client.GetAsync("/backup", Cancellation);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal("application/zip", response.Content.Headers.ContentType.MediaType);
    var disposition = response.Content.Headers.ContentDisposition;
    Assert.Equal("attachment", disposition.DispositionType);
    Assert.Matches(@"schoolhelpdesk-\d{4}-\d{2}-\d{2}\.zip", disposition.FileName);
    using var stream = await response.Content.ReadAsStreamAsync(Cancellation);
    using var archive = new ZipArchive(stream);
    Assert.Contains(archive.Entries, e => e.FullName.EndsWith("/a.txt", StringComparison.Ordinal));
  }
}
