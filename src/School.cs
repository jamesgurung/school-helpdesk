using System.Text.Json.Serialization;
using CsvHelper;

namespace SchoolHelpdesk;

public class School
{
  public static School Instance { get; set; }

  internal School Copy() => (School)MemberwiseClone();

  public string SchoolName { get; set; }
  public string AppWebsite { get; set; }
  public string HelpdeskEmail { get; set; }
  public string DebugEmail { get; set; }
  public string ForwardingProvider { get; set; }
  public string SyncApiKey { get; set; }
  public bool NotifyFirstManager { get; set; }
  public IList<string> Admins { get; set; }
  public IList<string> Managers { get; set; }
  public IList<string> Dispatchers { get; set; }

  public ILookup<string, Parent> ParentsByEmail { get; set; }
  public Dictionary<string, Staff> StaffByEmail { get; set; }
  internal Dictionary<int, Staff> StaffById { get; set; } = [];

  public string UsersJson { get; set; }

  public string HtmlEmailTemplate { get; set; }
  public string TextEmailTemplate { get; set; }

  public List<Holiday> Holidays { get; set; }
  public HashSet<string> BlockedEmails { get; set; }
  public HashSet<string> BlockedDomains { get; set; }
}

[CsvRecord]
public partial class CsvStudent
{
  public int? Id { get; set; }
  public string FirstName { get; set; }
  public string LastName { get; set; }
  public string TutorGroup { get; set; }
  public string Relationship { get; set; }
  public string ParentTitle { get; set; }
  public string ParentFirstName { get; set; }
  public string ParentLastName { get; set; }
  public string ParentEmailAddress { get; set; }
  public string ParentPhoneNumber { get; set; }
}

[CsvRecord]
public partial class CsvStaff
{
  public int? Id { get; set; }
  public string Email { get; set; }
  public string Title { get; set; }
  public string FirstName { get; set; }
  public string LastName { get; set; }
}

public class Parent
{
  public string Name { get; set; }
  public string Email { get; set; }
  public string Phone { get; set; }
  public List<Student> Children { get; set; }
}

public class Student
{
  public int? Id { get; set; }
  public string FirstName { get; set; }
  public string LastName { get; set; }
  public string TutorGroup { get; set; }
  public string ParentRelationship { get; set; }
}

public class Staff
{
  public int? Id { get; set; }
  public string Email { get; set; }
  public string Name { get; set; }
  [JsonIgnore]
  public string FirstName { get; set; }
}

[CsvRecord]
public partial class Holiday
{
  public DateOnly Start { get; set; }
  public DateOnly End { get; set; }
}
