namespace SchoolHelpdesk.Tests.Infrastructure;

internal class TicketScenario
{
  public const string Owner = "teacher@example.test";
  public const string Other = "colleague@example.test";
  public const string ParentEmail = "parent@family.example.test";
  public const string ParentName = "Ms J Lane";
  public static readonly DateTime Opened = new(2025, 1, 6, 9, 0, 0, DateTimeKind.Utc);
  public TestStorage Storage { get; } = new();

  public TicketScenario()
  {
    School.Instance.HelpdeskEmail = "helpdesk@example.test";
    School.Instance.StaffByEmail = new(StringComparer.OrdinalIgnoreCase)
    {
      [Owner] = new Staff { Id = 1, Email = Owner, Name = "Mr J Reed", FirstName = "James" },
      [Other] = new Staff { Id = 2, Email = Other, Name = "Ms L West", FirstName = "Lisa" }
    };
    School.Instance.StaffById = School.Instance.StaffByEmail.Values.ToDictionary(staff => staff.Id.Value);
    var parents = new Parent[]
    {
      new() { Email = ParentEmail, Name = ParentName, Children = [
        new() { Id = 10, FirstName = "Ash", LastName = "Lane", TutorGroup = "7A", ParentRelationship = "Mother" },
        new() { Id = 11, FirstName = "Sam", LastName = "Lane", TutorGroup = "8A", ParentRelationship = "Mother" }
      ] },
      new() { Email = ParentEmail, Name = "Mr B Lane", Phone = "01234 567890", Children = [
        new() { Id = 11, FirstName = "Sam", LastName = "Lane", TutorGroup = "8A", ParentRelationship = "Father" }
      ] }
    };
    School.Instance.ParentsByEmail = parents.ToLookup(p => p.Email, StringComparer.OrdinalIgnoreCase);
  }

  public void SeedTicket(int id = 1, string assignee = Owner, int studentId = 10)
  {
    var staff = School.Instance.StaffByEmail[assignee];
    var parent = School.Instance.ParentsByEmail[ParentEmail].First();
    var student = parent.Children.Single(s => s.Id == studentId);
    Storage.SeedTicket(id, new TicketEntity
    {
      PartitionKey = assignee, AssigneeId = staff.Id, AssigneeName = staff.Name, Title = "Homework",
      ParentEmail = parent.Email, ParentName = parent.Name, ParentRelationship = student.ParentRelationship,
      StudentId = student.Id, StudentFirstName = student.FirstName, StudentLastName = student.LastName,
      TutorGroup = student.TutorGroup, Created = Opened, LastUpdated = Opened, WaitingSince = Opened
    });
  }
}
