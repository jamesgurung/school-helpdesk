using System.Net;
using SchoolHelpdesk.Tests.Infrastructure;
using static SchoolHelpdesk.Tests.Infrastructure.TicketScenario;

namespace SchoolHelpdesk.Tests.Integration.Directory;

[Collection("School state")]
[Trait("Category", "Integration")]
[Trait("Feature", "Directory")]
public class BlocklistTests(AppFactory factory)
{
  private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
  private readonly TicketScenario scenario = new();

  [Theory]
  [InlineData(ParentEmail)]
  [InlineData("family.example.test")]
  [InlineData("EXAMPLE.TEST")]
  public async Task Block_RegisteredParentOrAncestorDomain_PreservesBlocklist(string entry)
  {
    using var client = factory.SignedIn(Owner, AuthConstants.Manager);

    using var response = await client.GetAsync($"/block/{entry}", Cancellation);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal("Cannot block an existing parent email address or domain.", await response.Content.ReadAsStringAsync(Cancellation));
    Assert.Empty(scenario.Storage.GetBlob("config", "blocklist.txt"));
    Assert.Empty(School.Instance.BlockedEmails);
    Assert.Empty(School.Instance.BlockedDomains);
  }

  [Theory]
  [InlineData("NOISE@UNKNOWN.TEST", true)]
  [InlineData("OTHER.TEST", false)]
  public async Task Block_UnknownSenderTwice_PersistsOneNormalisedEntry(string entry, bool email)
  {
    using var client = factory.SignedIn(Owner, AuthConstants.Manager);
    var lower = entry.ToLowerInvariant();

    Assert.Equal($"Blocked: {lower}", await client.GetStringAsync($"/block/{entry}", Cancellation));
    Assert.Equal($"Blocked: {lower}", await client.GetStringAsync($"/block/{lower}", Cancellation));

    Assert.Equal(lower, scenario.Storage.GetBlob("config", "blocklist.txt"));
    Assert.Equal(lower, Assert.Single(email ? School.Instance.BlockedEmails : School.Instance.BlockedDomains));
  }

  [Fact]
  public async Task Block_UploadFails_PreservesLiveBlocklist()
  {
    scenario.Storage.BeforeConfigUpload(_ => throw new IOException("Write failed."));

    await Assert.ThrowsAsync<IOException>(() => BlobService.TryAddToBlocklistAsync("other.test"));

    Assert.Empty(School.Instance.BlockedDomains);
    Assert.Empty(scenario.Storage.GetBlob("config", "blocklist.txt"));
  }

  [Theory]
  [InlineData("other.test", true)]
  [InlineData("new@example.test", false)]
  public async Task Block_DuringDirectoryUpload_ChecksNewDirectoryAndPublishesAfterUpload(string entry, bool allowed)
  {
    var staff = scenario.Storage.GetBlob("config", "staff.csv") + "1,teacher@example.test,Dr,Erin,Chen\n";
    var students = scenario.Storage.GetBlob("config", "students.csv") + "3,New,Pupil,7A,Carer,,,,new@example.test,\n";
    Task<bool> block = null;
    scenario.Storage.BeforeConfigUpload(name =>
    {
      if (name == "staff.csv") block = BlobService.TryAddToBlocklistAsync(entry);
    });

    Assert.True(await BlobService.TryUpdateDirectoryAsync(staff, students));

    Assert.Equal(allowed, await block);
    Assert.Equal(allowed ? entry : string.Empty, scenario.Storage.GetBlob("config", "blocklist.txt"));
    Assert.Equal(allowed, School.Instance.BlockedDomains.Contains(entry));
    Assert.Empty(School.Instance.BlockedEmails);
  }

  [Fact]
  public async Task Block_OrdinaryStaff_ReturnsForbiddenWithoutAddingEntry()
  {
    using var client = factory.SignedIn(Owner);
    using var response = await client.GetAsync("/block/other.test", Cancellation);
    Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    Assert.Empty(scenario.Storage.GetBlob("config", "blocklist.txt"));
  }

  [Fact]
  public async Task Block_MissingBlocklistBlob_PersistsFirstEntry()
  {
    scenario.Storage.RemoveBlob("config", "blocklist.txt");
    await BlobService.LoadConfigAsync();
    using var client = factory.SignedIn(Owner, AuthConstants.Manager);

    var exception = await Record.ExceptionAsync(async () => await client.GetStringAsync("/block/other.test", Cancellation));

    Assert.Null(exception);
    Assert.Equal("other.test", scenario.Storage.GetBlob("config", "blocklist.txt"));
  }
}
