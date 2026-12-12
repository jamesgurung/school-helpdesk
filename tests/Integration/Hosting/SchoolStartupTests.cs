using Azure;
using Microsoft.Extensions.Configuration;
using SchoolHelpdesk.Tests.Infrastructure;

namespace SchoolHelpdesk.Tests.Integration.Hosting;

[Collection("School state")]
[Trait("Category", "Integration")]
[Trait("Infrastructure", "InProcess")]
[Trait("Feature", "Hosting")]
public class SchoolStartupTests
{
  [Theory]
  [InlineData(null)]
  [InlineData("Other")]
  public async Task Start_InvalidProvider_RejectsConfigurationBeforeReplacingTheSchool(string provider)
  {
    _ = new TestStorage();
    var original = School.Instance;
    using var configuration = new ConfigurationManager { ["ForwardingProvider"] = provider };
    var startup = new SchoolStartup(configuration);

    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => startup.StartAsync(TestContext.Current.CancellationToken));

    Assert.Contains("Microsoft or Google", error.Message);
    Assert.Same(original, School.Instance);
  }

  [Theory]
  [InlineData(null, "test-inbound", typeof(InvalidOperationException))]
  [InlineData("test-token", null, typeof(InvalidOperationException))]
  [InlineData("test-token", "test-inbound", typeof(UriFormatException))]
  public async Task Start_InvalidServiceSettings_RejectsConfigurationBeforeLoadingDirectory(string token, string inboundKey, Type expectedError)
  {
    _ = new TestStorage();
    using var configuration = new ConfigurationManager
    {
      ["ForwardingProvider"] = "Google",
      ["StorageAccountName"] = "schooltest",
      ["StorageAccountKey"] = Convert.ToBase64String(new byte[32]),
      ["PostmarkServerToken"] = token,
      ["PostmarkInboundAuthKey"] = inboundKey,
      ["DebugEmail"] = "debug@example.test",
      ["AIFoundryEndpoint"] = "https://invalid endpoint"
    };
    var startup = new SchoolStartup(configuration);

    var error = await Record.ExceptionAsync(() => startup.StartAsync(TestContext.Current.CancellationToken));

    Assert.IsType(expectedError, error);
    if (error is InvalidOperationException) Assert.Contains("Postmark", error.Message);
  }

  [Theory]
  [InlineData("microsoft")]
  [InlineData("GOOGLE")]
  public async Task Initialize_ValidProvider_LoadsSchoolDirectoryAndReplacesStaleTicketCache(string provider)
  {
    var storage = new TestStorage();
    var updated = new DateTime(2026, 3, 30, 8, 0, 0, DateTimeKind.Utc);
    storage.SeedTicket(12, new TicketEntity { PartitionKey = "lee@example.test", LastUpdated = updated });
    TableService.SetLastUpdatedCache(12, "old@example.test", updated.AddDays(-1));
    using var configuration = new ConfigurationManager
    {
      ["ForwardingProvider"] = provider,
      ["SchoolName"] = "West Park",
      ["Admins"] = " lee@example.test ,, pat@example.test, ",
      ["Managers"] = " manager@example.test ",
      ["Dispatchers"] = " staff@example.test ,, ",
      ["NotifyFirstManager"] = "true"
    };
    var startup = new SchoolStartup(configuration);

    await startup.InitializeAsync(() => storage.SetBlob("config", "staff.csv",
      "Id,Email,Title,FirstName,LastName\n1,lee@example.test,Ms,Lee,West\n"));

    Assert.Equal(provider, School.Instance.ForwardingProvider);
    Assert.Equal("West Park", School.Instance.SchoolName);
    Assert.Equal(["lee@example.test", "pat@example.test"], School.Instance.Admins);
    Assert.Equal(["manager@example.test"], School.Instance.Managers);
    Assert.Equal(["staff@example.test"], School.Instance.Dispatchers);
    Assert.True(School.Instance.NotifyFirstManager);
    Assert.Equal("Lee", School.Instance.StaffByEmail["lee@example.test"].FirstName);
    Assert.Equal(updated, await TableService.GetTicketCacheItemAsync(12, "lee@example.test"));
  }

  [Fact]
  public async Task Initialize_MissingDirectory_FailsBeforeReplacingTheTicketCache()
  {
    var storage = new TestStorage();
    storage.RemoveBlob("config", "staff.csv");
    var updated = new DateTime(2026, 3, 30, 8, 0, 0, DateTimeKind.Utc);
    TableService.SetLastUpdatedCache(12, "lee@example.test", updated);
    using var configuration = new ConfigurationManager { ["ForwardingProvider"] = "Microsoft" };
    var startup = new SchoolStartup(configuration);

    var error = await Assert.ThrowsAsync<RequestFailedException>(() => startup.InitializeAsync(() => { }));

    Assert.Empty(School.Instance.Dispatchers);
    Assert.Equal(404, error.Status);
    Assert.Equal(updated, await TableService.GetTicketCacheItemAsync(12, "lee@example.test"));
  }
}
