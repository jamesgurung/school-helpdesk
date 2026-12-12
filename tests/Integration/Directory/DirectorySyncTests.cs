using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;
using SchoolHelpdesk.Tests.Infrastructure;

namespace SchoolHelpdesk.Tests.Integration.Directory;

[Collection("School state")]
[Trait("Category", "Integration")]
[Trait("Feature", "Directory")]
public class DirectorySyncTests(AppFactory factory)
{
  private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
  private readonly TestStorage storage = new();
  private const string StaffCsv = "Id,Email,Title,FirstName,LastName\n2,teacher@example.test,Ms,Anna,West\n";
  private const string StudentsCsv = "Id,FirstName,LastName,TutorGroup,Relationship,ParentTitle,ParentFirstName,ParentLastName,ParentEmailAddress,ParentPhoneNumber\n3,Casey,Lee,7A,Carer,Mrs,Alex,Lee,parent@example.test,\n";

  [Theory]
  [InlineData(null, "key", HttpStatusCode.Conflict)]
  [InlineData("key", "wrong", HttpStatusCode.Unauthorized)]
  public async Task UploadDirectory_DisabledOrWrongKey_RejectsRequest(string configuredKey, string suppliedKey, HttpStatusCode expected)
  {
    School.Instance.SyncApiKey = configuredKey;
    using var client = factory.CreateClient();
    client.DefaultRequestHeaders.Add("X-Api-Key", suppliedKey);
    using var response = await client.PutAsync("/api/users", null, Cancellation);

    Assert.Equal(expected, response.StatusCode);
    Assert.Empty(School.Instance.StaffByEmail);
  }

  [Theory]
  [InlineData("staff", "students", "")]
  [InlineData("staff", "staff", "content")]
  [InlineData("students", "students", "content")]
  [InlineData("staff", "parents", "content")]
  [InlineData("unknown", "students", "content")]
  [InlineData("staff", null, null)]
  public async Task UploadDirectory_IncompleteFileSet_ReturnsBadRequestWithoutOverwritingFiles(string first, string second, string contents)
  {
    using var form = new MultipartFormDataContent { { new StringContent(StaffCsv), first, "first.csv" } };
    if (second != null)
      form.Add(new StringContent(contents), second, "second.csv");

    await AssertUploadRejectedAsync(form);
  }

  [Theory]
  [InlineData(null)]
  [InlineData("text/plain")]
  [InlineData("multipart/form-data")]
  [InlineData("multipart/form-data; boundary=wrong")]
  [InlineData("multipart/form-data; boundary=uploa")]
  [InlineData("multipart/form-data; boundary=upload")]
  public async Task UploadDirectory_InvalidOrTruncatedForm_ReturnsBadRequestWithoutOverwritingFiles(string contentType)
  {
    using var form = new StringContent(
      $"--upload\r\nContent-Disposition: form-data; name=\"staff\"; filename=\"staff.csv\"\r\n\r\n{StaffCsv}\r\n" +
      "--upload\r\nContent-Disposition: form-data; name=\"students\"; filename=\"students.csv\"\r\n\r\ntruncated");
    form.Headers.ContentType = contentType is null ? null : MediaTypeHeaderValue.Parse(contentType);

    await AssertUploadRejectedAsync(form);
  }

  [Theory]
  [InlineData("Id,Email,Title,FirstName\n2,teacher@example.test,Ms,Anna\n", StudentsCsv)]
  [InlineData("Id,Email,Title,FirstName,LastName,EMAIL\n2,teacher@example.test,Ms,Anna,West,other@example.test\n", StudentsCsv)]
  [InlineData(StaffCsv + "3,TEACHER@example.test,Mr,Lee,Smith\n", StudentsCsv)]
  [InlineData(StaffCsv + "2,other@example.test,Mr,Lee,Smith\n", StudentsCsv)]
  [InlineData("Id,Email,Title,FirstName,LastName\n", StudentsCsv)]
  [InlineData("Id,Email,Title,FirstName,LastName\n2,,Ms,Anna,West\n", StudentsCsv)]
  [InlineData("Id,Email,Title,FirstName,LastName\n-3,test@example.test,Ms,Test,Teacher\n", StudentsCsv)]
  [InlineData(StaffCsv, "Id,FirstName,LastName,TutorGroup,Relationship,ParentTitle,ParentFirstName,ParentLastName,ParentEmailAddress,ParentPhoneNumber\n")]
  [InlineData(StaffCsv, "Id,FirstName,LastName,TutorGroup,Relationship,ParentTitle,ParentFirstName,ParentLastName,ParentEmailAddress,ParentPhoneNumber\n-1,Test,Child,7A,Carer,Mrs,Test,Parent,test@example.test,\n")]
  [InlineData(StaffCsv + "3,other@example.test,Mr,,Smith\n", StudentsCsv)]
  [InlineData(StaffCsv + "3,other@example.test,Mr,Lee,Smith,extra\n", StudentsCsv)]
  [InlineData(StaffCsv, "not a roster")]
  [InlineData(StaffCsv, StudentsCsv + "4,Missing,Fields\n")]
  [InlineData(StaffCsv, StudentsCsv + "invalid,Casey,Lee,7A,Carer,Mrs,Alex,Lee,parent@example.test,\n")]
  [InlineData(StaffCsv, StudentsCsv + "4,\"Unclosed,Lee,7A,Carer,Mrs,Alex,Lee,parent@example.test,\n")]
  public async Task UploadDirectory_InvalidCsv_PreservesBothFilesAndLiveDirectory(string staff, string students)
  {
    var school = School.Instance;
    var users = school.UsersJson;
    using var form = new MultipartFormDataContent
    {
      { new StringContent(staff), "staff", "staff.csv" },
      { new StringContent(students), "students", "students.csv" }
    };

    await AssertUploadRejectedAsync(form);

    Assert.Same(school, School.Instance);
    Assert.Empty(school.StaffByEmail);
    Assert.Empty(school.ParentsByEmail);
    Assert.Equal(users, school.UsersJson);
  }

  [Fact]
  public async Task UploadDirectory_LastAdministratorRemoved_PreservesCurrentDirectory()
  {
    storage.SetBlob("config", "staff.csv", StaffCsv);
    storage.SetBlob("config", "students.csv", StudentsCsv);
    await BlobService.LoadConfigAsync();
    var school = School.Instance;
    school.Admins = ["TEACHER@example.test"];
    using var form = new MultipartFormDataContent
    {
      { new StringContent("Id,Email,Title,FirstName,LastName\n4,other@example.test,Mr,Lee,Smith\n"), "staff", "staff.csv" },
      { new StringContent(StudentsCsv), "students", "students.csv" }
    };

    await AssertUploadRejectedAsync(form);

    Assert.Same(school, School.Instance);
    Assert.True(school.StaffByEmail.ContainsKey("teacher@example.test"));
  }

  [Theory]
  [InlineData(StatusCodes.Status400BadRequest)]
  [InlineData(StatusCodes.Status413PayloadTooLarge)]
  public async Task UploadDirectory_RejectedRequestBody_PreservesHttpStatus(int status)
  {
    var result = await SendFailedUploadAsync(new BadHttpRequestException("Invalid request body.", status));

    Assert.Equal(status, result.Response.StatusCode);
  }

  [Fact]
  public async Task UploadDirectory_BufferingFails_ReportsServerError()
  {
    var error = new IOException("Temporary storage unavailable.");
    var thrown = await Assert.ThrowsAsync<IOException>(() => SendFailedUploadAsync(error));

    Assert.Same(error, thrown);
  }

  private async Task<HttpContext> SendFailedUploadAsync(IOException error)
  {
    School.Instance.SyncApiKey = "test-key";
    var body = new Pipe();
    await body.Writer.CompleteAsync(error);
    await using var stream = body.Reader.AsStream();

    return await factory.Server.SendAsync(context =>
    {
      context.Request.Scheme = "https";
      context.Request.Host = new HostString(School.Instance.AppWebsite);
      context.Request.Method = HttpMethods.Put;
      context.Request.Path = "/api/users";
      context.Request.Headers["X-Api-Key"] = "test-key";
      context.Request.ContentType = "multipart/form-data; boundary=upload";
      context.Request.Body = stream;
    }, Cancellation);
  }

  private async Task AssertUploadRejectedAsync(HttpContent form)
  {
    var originalStaff = storage.GetBlob("config", "staff.csv");
    var originalStudents = storage.GetBlob("config", "students.csv");
    School.Instance.SyncApiKey = "test-key";
    using var client = factory.CreateClient();
    client.DefaultRequestHeaders.Add("X-Api-Key", "test-key");

    using var response = await client.PutAsync("/api/users", form, Cancellation);

    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    Assert.Equal(originalStaff, storage.GetBlob("config", "staff.csv"));
    Assert.Equal(originalStudents, storage.GetBlob("config", "students.csv"));
  }

  [Fact]
  public async Task UploadDirectory_RepeatedStudentAndBlankEmails_KeepsBothParentContactsAndSkipsRowsWithoutEmail()
  {
    School.Instance.SyncApiKey = "test-key";
    using var client = factory.CreateClient();
    client.DefaultRequestHeaders.Add("X-Api-Key", "test-key");
    using var form = new MultipartFormDataContent
    {
      { new StringContent(StaffCsv + ",,Ms,Skipped,West\n"), "staff", "staff.csv" },
      { new StringContent(StudentsCsv +
          "3,Casey,Lee,7A,Carer,Mr,Sam,Lee,parent@example.test,\n" +
          ",Other,Student,8B,Carer,,,,,\n"), "students", "students.csv" }
    };

    using var response = await client.PutAsync("/api/users", form, Cancellation);

    Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    Assert.Single(School.Instance.StaffByEmail);
    var parents = Assert.Single(School.Instance.ParentsByEmail);
    Assert.Equal(["Mrs A Lee", "Mr S Lee"], parents.Select(p => p.Name));
    Assert.All(parents, parent => Assert.Equal(3, Assert.Single(parent.Children).Id));
  }

  [Fact]
  public async Task UploadDirectory_ValidPair_PersistsFilesAndReloadsSchoolDirectory()
  {
    School.Instance.SyncApiKey = "test-key";
    using var client = factory.CreateClient();
    client.DefaultRequestHeaders.Add("X-Api-Key", "test-key");
    using var form = new MultipartFormDataContent
    {
      { new StringContent(StudentsCsv), "students", "pupils.csv" },
      { new StringContent(StaffCsv), "staff", "teachers.csv" }
    };

    using var response = await client.PutAsync("/api/users", form, Cancellation);

    Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    Assert.Equal(StaffCsv, storage.GetBlob("config", "staff.csv"));
    Assert.Equal(StudentsCsv, storage.GetBlob("config", "students.csv"));
    Assert.Equal("Ms A West", School.Instance.StaffByEmail["teacher@example.test"].Name);
    var parent = Assert.Single(School.Instance.ParentsByEmail["parent@example.test"]);
    Assert.Equal("Casey", Assert.Single(parent.Children).FirstName);
  }
}
