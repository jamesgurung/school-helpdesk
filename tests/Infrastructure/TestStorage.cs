using Azure.Storage;

namespace SchoolHelpdesk.Tests.Infrastructure;

// Tests that touch the application's process-wide services share the "School state" collection.
// Each test gets fresh clients, cache, sequence, directory and configuration blobs.
internal sealed class TestStorage
{
  private readonly MemoryTicketTable table = new();
  private readonly Dictionary<string, MemoryBlobContainer> containers = new()
  {
    ["messages"] = new("messages"),
    ["attachments"] = new("attachments"),
    ["config"] = new("config")
  };

  public TestStorage()
  {
    School.Instance = new()
    {
      SchoolName = "Test School",
      AppWebsite = "school.example.test",
      HelpdeskEmail = "helpdesk@example.test",
      ForwardingProvider = "Microsoft",
      Admins = [],
      Managers = [],
      Dispatchers = [],
      Holidays = [],
      StaffByEmail = [with(StringComparer.OrdinalIgnoreCase)],
      ParentsByEmail = Array.Empty<Parent>().ToLookup(p => p.Email, StringComparer.OrdinalIgnoreCase),
      BlockedEmails = [with(StringComparer.OrdinalIgnoreCase)],
      BlockedDomains = [with(StringComparer.OrdinalIgnoreCase)],
      UsersJson = """{"parents":[],"staff":[]}""",
      HtmlEmailTemplate = "<p>{{body}}</p>",
      TextEmailTemplate = "{{body}}"
    };

    StaticField.Set(typeof(TableService), "ticketsClient", table);
    TableService.HydrateCacheAsync().GetAwaiter().GetResult();
    StaticField.Set(typeof(BlobService), "messagesClient", containers["messages"]);
    StaticField.Set(typeof(BlobService), "attachmentsClient", containers["attachments"]);
    StaticField.Set(typeof(BlobService), "configClient", containers["config"]);
    StaticField.Set(typeof(BlobService), "sharedKeyCredential", new StorageSharedKeyCredential("schooltest", Convert.ToBase64String(new byte[32])));
    SetBlob("config", "students.csv", "Id,FirstName,LastName,TutorGroup,Relationship,ParentTitle,ParentFirstName,ParentLastName,ParentEmailAddress,ParentPhoneNumber\n");
    SetBlob("config", "staff.csv", "Id,Email,Title,FirstName,LastName\n");
    SetBlob("config", "holidays.csv", "Start,End\n");
    SetBlob("config", "template.html", School.Instance.HtmlEmailTemplate);
    SetBlob("config", "template.txt", School.Instance.TextEmailTemplate);
    SetBlob("config", "blocklist.txt", string.Empty);
  }

  public void SeedTicket(int id, TicketEntity ticket, bool hydrateCache = true)
  {
    ticket.RowKey = id.ToRowKey();
    ticket.ETag = table.Store(ticket).Headers.ETag.Value;
    if (hydrateCache) TableService.HydrateCacheAsync().GetAwaiter().GetResult();
  }

  public void BeforeNextTicketUpdate(Action callback) => table.BeforeNextUpdate = callback;
  public void BeforeConfigUpload(Action<string> callback) => containers["config"].BeforeUpload = callback;

  public void SetBlob(string container, string name, string content) => containers[container].Blobs[name] = BinaryData.FromString(content);
  public string GetBlob(string container, string name) => containers[container].Blobs[name].ToString();
  public void RemoveBlob(string container, string name) => containers[container].Blobs.Remove(name);
}
