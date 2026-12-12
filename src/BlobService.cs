using System.Globalization;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Sas;
using CsvHelper;

namespace SchoolHelpdesk;

public static class BlobService
{
  public static void Configure(string connectionString, string accountName, string accountKey)
  {
    var blobClient = new BlobServiceClient(connectionString);
    messagesClient = blobClient.GetBlobContainerClient("messages");
    attachmentsClient = blobClient.GetBlobContainerClient("attachments");
    configClient = blobClient.GetBlobContainerClient("config");
    sharedKeyCredential = new StorageSharedKeyCredential(accountName, accountKey);
  }

  private static BlobContainerClient messagesClient;
  private static BlobContainerClient attachmentsClient;
  private static BlobContainerClient configClient;
  private static StorageSharedKeyCredential sharedKeyCredential;
  private static readonly SemaphoreSlim ConfigLock = new(1, 1);

  public static async Task<List<Message>> GetMessagesAsync(int ticketId)
  {
    var blobClient = messagesClient.GetBlobClient($"{ticketId.ToRowKey()}.json");
    var content = await blobClient.DownloadContentAsync();
    var messages = content.Value.Content.ToObjectFromJson<List<Message>>(JsonSerializerOptions.Web);
    foreach (var attachment in messages.Where(o => o.Attachments is not null).SelectMany(o => o.Attachments))
    {
      attachment.Url = GetAttachmentSasUrl(attachment.Url, attachment.FileName);
    }
    return messages;
  }

  public static async Task CreateConversationAsync(int ticketId, params List<Message> messages)
  {
    var blobClient = messagesClient.GetBlobClient($"{ticketId.ToRowKey()}.json");
    await blobClient.UploadAsync(BinaryData.FromObjectAsJson(messages, JsonSerializerOptions.Web));
  }

  public static async Task<List<Message>> AppendMessagesAsync(int ticketId, params List<Message> newMessages)
  {
    var blobClient = messagesClient.GetBlobClient($"{ticketId.ToRowKey()}.json");
    var existingContent = await blobClient.DownloadContentAsync();
    var messages = existingContent.Value.Content.ToObjectFromJson<List<Message>>(JsonSerializerOptions.Web) ?? [];
    messages.AddRange(newMessages);
    await blobClient.UploadAsync(BinaryData.FromObjectAsJson(messages, JsonSerializerOptions.Web), true);
    return messages;
  }

  public static string GetAttachmentSasUrl(string blobName, string fileName)
  {
    var builder = new BlobSasBuilder
    {
      BlobContainerName = "attachments",
      BlobName = blobName,
      Resource = "b",
      StartsOn = DateTime.UtcNow.AddMinutes(-2),
      ExpiresOn = DateTime.UtcNow.AddDays(1),
      Protocol = SasProtocol.Https,
      ContentDisposition = $"inline; filename=\"{fileName}\"; filename*=UTF-8''{Uri.EscapeDataString(fileName)}"
    };
    builder.SetPermissions(BlobSasPermissions.Read);
    return $"{attachmentsClient.Uri}/{blobName}?{builder.ToSasQueryParameters(sharedKeyCredential)}";
  }

  public static async Task<string> UploadAttachmentAsync(Stream fileStream, string fileName)
  {
    var fileId = Guid.NewGuid().ToString("N");
    var extension = Path.GetExtension(fileName);
    var blobName = $"{fileId}{extension}";
    var blobClient = attachmentsClient.GetBlobClient(blobName);
    await blobClient.UploadAsync(fileStream, true);
    return blobName;
  }

  public static async Task UpdateDataFileAsync(string fileName, string content)
  {
    ArgumentNullException.ThrowIfNull(fileName);
    ArgumentNullException.ThrowIfNull(content);
    var blobClient = configClient.GetBlobClient(fileName);
    await blobClient.UploadAsync(BinaryData.FromString(content), true);
  }

  public static Task LoadConfigAsync() => LoadConfigAsync(null);

  internal static Task<bool> TryUpdateDirectoryAsync(string staffCsv, string studentsCsv) => LoadConfigAsync((staffCsv, studentsCsv));

  private static async Task<bool> LoadConfigAsync((string Staff, string Students)? upload)
  {
    await ConfigLock.WaitAsync();
    try
    {
      // Keep the current school available until the complete replacement is ready.
      var current = School.Instance;
      var school = current.Copy();
      try
      {
        await LoadDirectoryAsync(school, upload);
        if (upload.HasValue && current.Admins.Any(current.StaffByEmail.ContainsKey) && !school.Admins.Any(school.StaffByEmail.ContainsKey))
          return false;
      }
      catch (Exception ex) when (upload.HasValue && ex is CsvFormatException or InvalidDataException)
      {
        return false;
      }

      var htmlTemplate = await configClient.GetBlobClient("template.html").DownloadContentAsync();
      school.HtmlEmailTemplate = htmlTemplate.Value.Content.ToString().ReplaceLineEndings("\n");
      var textTemplate = await configClient.GetBlobClient("template.txt").DownloadContentAsync();
      school.TextEmailTemplate = textTemplate.Value.Content.ToString().ReplaceLineEndings("\n");
      school.Holidays = await ReadCsvAsync<Holiday>("holidays.csv");
      SetBlocklist(school, await ReadBlocklistAsync(configClient.GetBlobClient("blocklist.txt")));

      if (upload is { } files)
      {
        await UpdateDataFileAsync("staff.csv", files.Staff);
        await UpdateDataFileAsync("students.csv", files.Students);
      }

      School.Instance = school;
      return true;
    }
    finally
    {
      ConfigLock.Release();
    }
  }

  private static async Task LoadDirectoryAsync(School school, (string Staff, string Students)? upload)
  {
    var students = (await ReadCsvAsync<CsvStudent>("students.csv", upload?.Students))
      .Where(s => !string.IsNullOrWhiteSpace(s.ParentEmailAddress))
      .OrderBy(s => s.ParentLastName).ThenBy(s => s.ParentFirstName).ThenBy(s => s.TutorGroup).ThenBy(s => s.LastName).ThenBy(s => s.FirstName).ToList();
    var staff = (await ReadCsvAsync<CsvStaff>("staff.csv", upload?.Staff))
      .Where(s => !string.IsNullOrWhiteSpace(s.Email))
      .OrderBy(s => s.LastName).ThenBy(s => s.FirstName).ThenBy(s => s.Email).ToList();

    // Staff Portal appends negative-ID test contacts even when no real records were exported.
    if (upload.HasValue && (staff.All(s => s.Id < 0) || students.All(s => s.Id < 0)))
      throw new InvalidDataException("Both directories must contain contacts.");

    school.StaffByEmail = [with(StringComparer.OrdinalIgnoreCase)];
    school.StaffById = [];
    foreach (var member in staff)
    {
      if (string.IsNullOrWhiteSpace(member.FirstName)) throw new InvalidDataException("Staff first name is required.");
      var entry = new Staff
      {
        Id = member.Id,
        Email = member.Email,
        Name = $"{member.Title} {member.FirstName[0]} {member.LastName}",
        FirstName = member.FirstName
      };
      if (!school.StaffByEmail.TryAdd(member.Email, entry)) throw new InvalidDataException("Duplicate staff email.");
      if (member.Id is { } id && !school.StaffById.TryAdd(id, entry)) throw new InvalidDataException("Duplicate staff ID.");
    }

    var studentsByParent = students
      .Select(s => new
      {
        s.Id,
        s.FirstName,
        s.LastName,
        s.TutorGroup,
        ParentEmailAddress = s.ParentEmailAddress.ToLowerInvariant(),
        ParentPhoneNumber = FormatPhoneNumber(s.ParentPhoneNumber),
        s.Relationship,
        ParentName = $"{s.ParentTitle} {(string.IsNullOrEmpty(s.ParentFirstName) ? string.Empty : $"{s.ParentFirstName[0]} ")}{s.ParentLastName}".Trim()
      }).GroupBy(s => $"{s.ParentEmailAddress}:{s.ParentName}", StringComparer.OrdinalIgnoreCase);

    var parents = studentsByParent.Select(g =>
      {
        var first = g.First();
        var name = string.IsNullOrWhiteSpace(first.ParentName) ? "Parent/Carer" : first.ParentName;
        return new Parent
        {
          Name = name,
          Email = first.ParentEmailAddress,
          Phone = first.ParentPhoneNumber,
          Children = g.Select(s => new Student { Id = s.Id, FirstName = s.FirstName, LastName = s.LastName, TutorGroup = s.TutorGroup, ParentRelationship = s.Relationship }).ToList()
        };
      }).ToList();

    school.ParentsByEmail = parents.ToLookup(o => o.Email, StringComparer.OrdinalIgnoreCase);

    var users = new
    {
      Parents = parents,
      Staff = school.StaffByEmail.Values
    };
    school.UsersJson = JsonSerializer.Serialize(users, JsonSerializerOptions.Web);
  }

  private static async Task<string[]> ReadBlocklistAsync(BlobClient blobClient)
  {
    try
    {
      var content = await blobClient.DownloadContentAsync();
      return content.Value.Content.ToString().ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }
    catch (RequestFailedException ex) when (ex.Status == 404)
    {
      return [];
    }
  }

  private static void SetBlocklist(School school, IReadOnlyCollection<string> lines)
  {
    school.BlockedEmails = lines.Where(l => l.Contains('@', StringComparison.Ordinal)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    school.BlockedDomains = lines.Where(l => !l.Contains('@', StringComparison.Ordinal)).ToHashSet(StringComparer.OrdinalIgnoreCase);
  }

  internal static async Task<bool> TryAddToBlocklistAsync(string entry)
  {
    await ConfigLock.WaitAsync();
    try
    {
      var school = School.Instance.Copy();
      var matchesParent = entry.Contains('@', StringComparison.Ordinal)
        ? school.ParentsByEmail.Contains(entry)
        : school.ParentsByEmail.Any(group =>
        {
          var domain = group.Key.Split('@')[^1];
          return string.Equals(domain, entry, StringComparison.OrdinalIgnoreCase)
            || domain.EndsWith("." + entry, StringComparison.OrdinalIgnoreCase);
        });
      if (matchesParent) return false;

      var entries = (await ReadBlocklistAsync(configClient.GetBlobClient("blocklist.txt"))).ToHashSet(StringComparer.OrdinalIgnoreCase);
      if (entries.Add(entry)) await UpdateDataFileAsync("blocklist.txt", string.Join("\n", entries));
      SetBlocklist(school, entries);
      School.Instance = school;
      return true;
    }
    finally
    {
      ConfigLock.Release();
    }
  }

  private static async Task<List<T>> ReadCsvAsync<T>(string blobName, string upload = null)
  {
    var config = new CsvReaderOptions
    {
      Encoding = Encoding.UTF8,
      FormatProvider = CultureInfo.InvariantCulture,
      Separator = ',',
      MalformedData = CsvMalformedDataHandling.Throw,
      MissingField = CsvMissingFieldHandling.Throw,
      FieldCountMismatch = upload is null ? CsvReaderOptions.Default.FieldCountMismatch : CsvFieldCountHandling.Throw
    };
    using TextReader reader = upload is null
      ? new StreamReader(await configClient.GetBlobClient(blobName).OpenReadAsync())
      : new StringReader(upload);
    using var csv = CsvReader.Create(reader, config);
    if (upload is not null && (!csv.TryValidateHeader<T>(out _) ||
      csv.Headers.Select(name => name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != csv.Headers.Count))
    {
      throw new InvalidDataException("Missing or duplicate CSV columns.");
    }

    var records = new List<T>();
    await foreach (var record in csv.GetRecordsAsync<T>())
    {
      records.Add(record);
    }
    return records;
  }

  private static string FormatPhoneNumber(string phoneNumber)
  {
    if (string.IsNullOrWhiteSpace(phoneNumber)) return null;
    var digits = new string(phoneNumber.Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray());
    if (digits.StartsWith("+44", StringComparison.Ordinal))
    {
      digits = digits[3..];
      if (digits.Length > 0 && digits[0] != '0') digits = "0" + digits;
    }
    return digits.Length != 11 ? digits : $"{digits[..5]} {digits[5..8]} {digits[8..11]}";
  }
}
