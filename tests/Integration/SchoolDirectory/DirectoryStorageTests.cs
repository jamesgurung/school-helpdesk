using System.Text.Json;
using Azure;
using SchoolHelpdesk.Tests.Infrastructure;

namespace SchoolHelpdesk.Tests.Integration.SchoolDirectory;

[Collection("School state")]
[Trait("Category", "Integration")]
[Trait("Feature", "SchoolDirectory")]
[Trait("Infrastructure", "InProcess")]
public class DirectoryStorageTests
{
  private readonly TestStorage storage = new();

  [Fact]
  public async Task LoadConfig_RelatedStudentsAndMixedCaseMail_GroupsChildrenAndNormalisesDirectory()
  {
    var students = storage.GetBlob("config", "students.csv") +
      "1,Sam,Turner,8B,Carer,Ms,Léa,Turner,PARENT@example.test,+44 7700-900-173\n" +
      "2,Ali,Turner,7A,Carer,Ms,Léa,Turner,parent@example.test,+44 7700-900-173\n" +
      "3,Tess,Smith,9D,Carer,,,,other@example.test,\n" +
      "4,Skipped,Student,8B,Carer,Mr,R,Smith,,\n";
    await BlobService.UpdateDataFileAsync("students.csv", students);
    await BlobService.UpdateDataFileAsync("staff.csv", storage.GetBlob("config", "staff.csv") +
      "1,member@example.test,Dr,Erin,Chen\n2,,Mrs,Skipped,Staff\n");

    await BlobService.LoadConfigAsync();

    var school = School.Instance;
    var parent = Assert.Single(school.ParentsByEmail["Parent@Example.Test"]);
    Assert.Equal("Ms L Turner", parent.Name);
    Assert.Equal("parent@example.test", parent.Email);
    Assert.Equal("07700 900 173", parent.Phone);
    Assert.Equal(["Ali", "Sam"], parent.Children.Select(c => c.FirstName));
    Assert.Equal("Parent/Carer", Assert.Single(school.ParentsByEmail["other@example.test"]).Name);
    Assert.Equal(2, school.ParentsByEmail.Count);
    Assert.Single(school.StaffByEmail);
    Assert.Equal("Dr E Chen", school.StaffByEmail["MEMBER@EXAMPLE.TEST"].Name);
    using var users = JsonDocument.Parse(school.UsersJson);
    Assert.Equal(2, users.RootElement.GetProperty("parents").GetArrayLength());
    var staff = users.RootElement.GetProperty("staff")[0];
    Assert.Equal("member@example.test", staff.GetProperty("email").GetString());
    Assert.False(staff.TryGetProperty("firstName", out _));
  }

  [Fact]
  public async Task LoadConfig_TemplateHolidaysAndBlocklist_RefreshesSchoolConfiguration()
  {
    storage.SetBlob("config", "template.html", "<main>\r\n{{BODY}}\r\n</main>");
    storage.SetBlob("config", "template.txt", "Helpdesk\r\n{{BODY}}");
    storage.SetBlob("config", "holidays.csv", "Start,End\n2025-04-07,2025-04-21\n");
    storage.SetBlob("config", "blocklist.txt", " Sender@EXAMPLE.TEST \r\nsender@example.test\r\n MAIL.example \r\n");

    await BlobService.LoadConfigAsync();

    Assert.Equal("<main>\n{{BODY}}\n</main>", School.Instance.HtmlEmailTemplate);
    Assert.Equal("Helpdesk\n{{BODY}}", School.Instance.TextEmailTemplate);
    var holiday = Assert.Single(School.Instance.Holidays);
    Assert.Equal(new DateOnly(2025, 4, 7), holiday.Start);
    Assert.Equal(new DateOnly(2025, 4, 21), holiday.End);
    Assert.Single(School.Instance.BlockedEmails);
    Assert.Contains("sender@example.test", School.Instance.BlockedEmails);
    Assert.Contains("mail.example", School.Instance.BlockedDomains);
  }

  [Fact]
  public async Task LoadConfig_MissingOptionalBlocklist_InitialisesBothLists()
  {
    storage.RemoveBlob("config", "blocklist.txt");

    await BlobService.LoadConfigAsync();

    Assert.Empty(School.Instance.BlockedEmails);
    Assert.Empty(School.Instance.BlockedDomains);
  }

  [Theory]
  [InlineData("students.csv")]
  [InlineData("staff.csv")]
  [InlineData("holidays.csv")]
  [InlineData("template.html")]
  [InlineData("template.txt")]
  public async Task LoadConfig_MissingRequiredBlob_PropagatesStorageFailure(string file)
  {
    var school = School.Instance;
    storage.SetBlob("config", "staff.csv", "Id,Email,Title,FirstName,LastName\n1,member@example.test,Dr,Erin,Chen\n");
    storage.RemoveBlob("config", file);

    var error = await Assert.ThrowsAsync<RequestFailedException>(BlobService.LoadConfigAsync);

    Assert.Equal(404, error.Status);
    Assert.Contains(file, error.Message, StringComparison.Ordinal);
    Assert.Same(school, School.Instance);
    Assert.Empty(school.StaffByEmail);
  }

  [Fact]
  public async Task TryUpdateDirectory_MissingTemplate_PreservesCurrentConfigurationAndStoredFiles()
  {
    var school = School.Instance;
    var staff = storage.GetBlob("config", "staff.csv");
    var students = storage.GetBlob("config", "students.csv");
    storage.RemoveBlob("config", "template.txt");

    var error = await Assert.ThrowsAsync<RequestFailedException>(() => BlobService.TryUpdateDirectoryAsync(
      staff + "1,member@example.test,Dr,Erin,Chen\n",
      students + ",Sam,Turner,8B,Carer,Ms,Léa,Turner,parent@example.test,\n"));

    Assert.Equal(404, error.Status);
    Assert.Equal(staff, storage.GetBlob("config", "staff.csv"));
    Assert.Equal(students, storage.GetBlob("config", "students.csv"));
    Assert.Same(school, School.Instance);
    Assert.Empty(school.StaffByEmail);
    Assert.Empty(school.ParentsByEmail);
  }
}
