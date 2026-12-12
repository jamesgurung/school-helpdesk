using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PostmarkDotNet;
using PostmarkDotNet.Webhooks;

namespace SchoolHelpdesk;

public static class Api
{
  public static void MapApiPaths(this WebApplication app)
  {
    ArgumentNullException.ThrowIfNull(app);
    app.MapGet("/", () => Results.Redirect("/tickets/"));
    app.MapGet("/tickets/{id:int}", (int id) => Results.Redirect($"/tickets/#{id}"));

    app.MapPost("/inbound", [AllowAnonymous] async ([FromBody] PostmarkInboundWebhookMessage message, [FromQuery] string auth) =>
    {
      await EmailService.ProcessInboundAsync(message, auth);
      return Results.Ok();
    });

    app.MapGet("/backup", [Authorize(Roles = AuthConstants.Administrator)] async (HttpContext context, CancellationToken ct) =>
    {
      var path = await BackupService.CreateBackupAsync(ct);
      context.Response.OnCompleted(() =>
      {
        File.Delete(path);
        return Task.CompletedTask;
      });
      return Results.File(path, "application/zip", $"schoolhelpdesk-{DateTime.UtcNow:yyyy-MM-dd}.zip");
    });

    var group = app.MapGroup("/api").DisableCookieRedirect().ValidateAntiforgery().RequireAuthorization();
    MapMaintenancePaths(group, app.Logger);
    MapTicketPaths(group);
    MapExternalPaths(app);
  }

  private static void MapMaintenancePaths(RouteGroupBuilder group, ILogger logger)
  {
    group.MapGet("/refresh", [Authorize(Roles = AuthConstants.Administrator)] async () =>
    {
      await BlobService.LoadConfigAsync();
      return Results.Content("Refreshed config cache", "text/plain");
    });

    group.MapGet("/recalculatestats", [Authorize(Roles = AuthConstants.Administrator)] async () =>
    {
      foreach (var ticket in await TableService.GetAllTicketsAsync())
      {
        var messages = await BlobService.GetMessagesAsync(int.Parse(ticket.RowKey, CultureInfo.InvariantCulture));
        var (first, average) = ResponseTimeCalculator.CalculateForTicket(ticket, messages);
        await TableService.SetLastUpdatedAsync(ticket, ticket.LastUpdated, false, first, average);
        if (logger.IsEnabled(LogLevel.Information))
          logger.LogInformation("Recalculated stats for ticket #{TicketId}", ticket.RowKey);
      }
      return Results.Content("Recalculated stats for all tickets", "text/plain");
    });
  }

  private static void MapTicketPaths(RouteGroupBuilder group)
  {
    group.MapGet("/tickets", async (HttpContext context) =>
    {
      var tickets = context.User.IsInRole(AuthConstants.Manager)
        ? await TableService.GetAllTicketsAsync()
        : await TableService.GetTicketsByAssigneeAsync(context.User.Identity.Name);
      return Results.Ok(tickets);
    });

    group.MapGet("/tickets/search", async (HttpContext context) =>
    {
      var tickets = context.User.IsInRole(AuthConstants.Manager)
        ? await TableService.GetAllTicketsAsync()
        : await TableService.GetTicketsByAssigneeAsync(context.User.Identity.Name);
      var studentIds = tickets.Select(t => t.StudentId).Where(id => id is not null).ToHashSet();
      var assigneeIds = tickets.Select(t => t.AssigneeId).Where(id => id is not null).ToHashSet();
      var students = School.Instance.ParentsByEmail.SelectMany(g => g).SelectMany(p => p.Children)
        .Where(s => s.Id is not null && studentIds.Contains(s.Id)).DistinctBy(s => s.Id)
        .Select(s => new { s.Id, s.FirstName, s.LastName, s.TutorGroup });
      var staff = School.Instance.StaffByEmail.Values
        .Where(s => s.Id is not null && assigneeIds.Contains(s.Id)).DistinctBy(s => s.Id)
        .Select(s => new { s.Id, s.Name, s.Email });
      return Results.Ok(new { tickets, students, staff });
    });

    group.MapPost("/tickets", [Authorize(Roles = AuthConstants.Dispatcher)] async (NewTicketEntity ticket, HttpContext context) =>
    {
      if (ticket is null)
        return Results.BadRequest("Ticket data is required.");

      if (string.IsNullOrWhiteSpace(ticket.PartitionKey) || string.IsNullOrWhiteSpace(ticket.AssigneeName))
        return Results.BadRequest("Assignee email and name are required.");

      if (!School.Instance.StaffByEmail.TryGetValue(ticket.PartitionKey, out var assignee))
        return Results.BadRequest("Assignee email does not match any staff member.");

      if (string.IsNullOrWhiteSpace(ticket.ParentEmail) || string.IsNullOrWhiteSpace(ticket.ParentName) || string.IsNullOrWhiteSpace(ticket.ParentRelationship))
        return Results.BadRequest("Parent email, name, and relationship are required.");

      if (ticket.StudentId is null &&
        (string.IsNullOrWhiteSpace(ticket.StudentFirstName) || string.IsNullOrWhiteSpace(ticket.StudentLastName) || string.IsNullOrWhiteSpace(ticket.TutorGroup)))
      {
        return Results.BadRequest("Student first name, last name, and tutor group are required.");
      }

      if (string.IsNullOrWhiteSpace(ticket.Title) || ticket.Title.Length > 40)
        return Results.BadRequest("Ticket title is required and must be 40 characters or less.");

      if (ticket.IsClosed)
        return Results.BadRequest("Cannot create a closed ticket.");

      var message = ticket.Message?.Trim();

      if (string.IsNullOrWhiteSpace(message))
        return Results.BadRequest("Initial message is required.");

      if (message.StartsWith('#', StringComparison.Ordinal))
        return Results.BadRequest("Message content cannot start with a hash (#).");

      var parent = School.Instance.ParentsByEmail[ticket.ParentEmail].FirstOrDefault(p => p.Name == ticket.ParentName);

      if (parent is null)
        return Results.BadRequest("Parent does not exist.");

      var child = parent.Children.FirstOrDefault(c => ticket.StudentId is not null
        ? c.Id == ticket.StudentId
        : string.Equals(c.FirstName, ticket.StudentFirstName, StringComparison.OrdinalIgnoreCase) &&
          string.Equals(c.LastName, ticket.StudentLastName, StringComparison.OrdinalIgnoreCase) && string.Equals(c.TutorGroup, ticket.TutorGroup, StringComparison.OrdinalIgnoreCase));

      if (child is null)
        return Results.BadRequest("Student does not match any child of the parent.");

      ticket.StudentId = child.Id;
      ticket.StudentFirstName = child.FirstName;
      ticket.StudentLastName = child.LastName;
      ticket.TutorGroup = child.TutorGroup;
      ticket.ParentRelationship = child.ParentRelationship;
      ticket.AssigneeId = assignee.Id;
      ticket.AssigneeName = assignee.Name;
      ticket.PartitionKey = assignee.Email;
      ticket.SelfAssignedAtCreation = string.Equals(ticket.PartitionKey, context.User.Identity.Name, StringComparison.OrdinalIgnoreCase);
      var user = School.Instance.StaffByEmail[context.User.Identity.Name].Name;
      var id = await TableService.CreateTicketAsync(ticket);
      var tasks = new List<Task>
      {
        BlobService.CreateConversationAsync(id, new Message { AuthorName = user, IsEmployee = true, Timestamp = ticket.LastUpdated, Content = message },
          new Message { AuthorName = user, IsEmployee = true, IsPrivate = true, Timestamp = ticket.LastUpdated, Content = $"#assign {assignee.Name}" }),
        EmailService.SendTicketCreatedEmailAsync(parent.Email, id, ticket.Title, user, GetSalutation(parent.Name))
      };
      if (ticket.SelfAssignedAtCreation == false)
      {
        tasks.Add(EmailService.SendTicketUpdateEmailAsync(id, ticket, assignee, TicketUpdateAction.Assigned));
      }
      await Task.WhenAll(tasks);
      return Results.Created((string)null, (TicketEntity)ticket);
    });

    group.MapGet("/tickets/{id:int}", async (int id, HttpContext context) =>
    {
      if (!context.User.IsInRole(AuthConstants.Manager) && !await TableService.TicketExistsAsync(context.User.Identity.Name, id))
      {
        return Results.Forbid();
      }
      var messages = await BlobService.GetMessagesAsync(id);
      return Results.Ok(messages);
    });

    group.MapPut("/tickets/{id:int}/assignee", [Authorize(Roles = AuthConstants.Manager)] async (int id, [FromBody] ChangeAssigneePayload payload, HttpContext context) =>
    {
      if (string.IsNullOrWhiteSpace(payload?.AssigneeEmail))
        return Results.BadRequest("Assignee email is required.");

      var newAssigneeEmail = payload.NewAssigneeEmail?.Trim();
      if (string.IsNullOrEmpty(newAssigneeEmail))
        return Results.BadRequest("New assignee email is required.");

      if (string.Equals(payload.AssigneeEmail, newAssigneeEmail, StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest("New assignee email cannot be the same as the current assignee email.");

      if (!School.Instance.StaffByEmail.TryGetValue(newAssigneeEmail, out var staff))
        return Results.BadRequest("New assignee email does not match any staff member.");

      var ticket = await TableService.ReassignTicketAsync(payload.AssigneeEmail, id, staff.Email, staff.Name, staff.Id);
      if (ticket.PartitionKey == payload.AssigneeEmail)
        return Results.Ok(ticket.LastUpdated);

      var currentUser = School.Instance.StaffByEmail[context.User.Identity.Name].Name;
      await BlobService.AppendMessagesAsync(id, new Message
      {
        AuthorName = currentUser,
        IsEmployee = true,
        Timestamp = ticket.LastUpdated,
        IsPrivate = true,
        Content = $"#assign {staff.Name}"
      });

      if (!string.Equals(staff.Email, context.User.Identity.Name, StringComparison.OrdinalIgnoreCase))
      {
        await EmailService.SendTicketUpdateEmailAsync(id, ticket, staff, TicketUpdateAction.Assigned);
      }

      if (payload.AssigneeEmail != "unassigned" && !string.Equals(payload.AssigneeEmail, context.User.Identity.Name, StringComparison.OrdinalIgnoreCase) && !ticket.IsClosed &&
        School.Instance.StaffByEmail.TryGetValue(payload.AssigneeEmail, out var oldAssignee))
      {
        await EmailService.SendTicketUpdateEmailAsync(id, ticket, oldAssignee, TicketUpdateAction.Unassigned);
      }

      return Results.Ok(ticket.LastUpdated);
    });

    group.MapPut("/tickets/{id:int}/student", [Authorize(Roles = AuthConstants.Manager)] async (int id, [FromBody] ChangeStudentPayload payload) =>
    {
      if (string.IsNullOrWhiteSpace(payload?.AssigneeEmail))
        return Results.BadRequest("Assignee email is required.");

      if (payload.StudentId is null &&
        (string.IsNullOrWhiteSpace(payload.StudentFirst) || string.IsNullOrWhiteSpace(payload.StudentLast)))
      {
        return Results.BadRequest("Student information is required.");
      }

      var entity = await TableService.GetTicketAsync(payload.AssigneeEmail, id);
      var parent = School.Instance.ParentsByEmail[entity.ParentEmail].FirstOrDefault(o => o.Name == entity.ParentName);
      if (parent is null)
        return Results.BadRequest("Parent associated with this ticket does not exist.");

      var child = parent.Children.FirstOrDefault(c => payload.StudentId is not null
        ? c.Id == payload.StudentId
        : string.Equals(c.FirstName, payload.StudentFirst, StringComparison.OrdinalIgnoreCase) &&
          string.Equals(c.LastName, payload.StudentLast, StringComparison.OrdinalIgnoreCase) &&
          (string.IsNullOrWhiteSpace(payload.StudentTutorGroup) || string.Equals(c.TutorGroup, payload.StudentTutorGroup, StringComparison.OrdinalIgnoreCase)));
      if (child is null)
        return Results.BadRequest("Student does not match any child of the parent associated with this ticket.");

      await TableService.ChangeTicketStudentAsync(entity, child);
      return Results.NoContent();
    });

    group.MapPut("/tickets/{id:int}/parent", [Authorize(Roles = AuthConstants.Manager)] async (int id, [FromBody] ChangeParentPayload payload) =>
    {
      if (string.IsNullOrWhiteSpace(payload?.AssigneeEmail))
        return Results.BadRequest("Assignee email is required.");

      if (string.IsNullOrWhiteSpace(payload?.NewParentName))
        return Results.BadRequest("New parent information is required.");

      var entity = await TableService.GetTicketAsync(payload.AssigneeEmail, id);
      var newParent = School.Instance.ParentsByEmail[entity.ParentEmail].FirstOrDefault(p => p.Name == payload.NewParentName);

      if (newParent is null)
        return Results.BadRequest("New parent does not exist.");

      Student currentStudent = null;
      if (entity.StudentFirstName is not null && entity.StudentLastName is not null)
      {
        currentStudent = newParent.Children.FirstOrDefault(c => entity.StudentId is not null
          ? c.Id == entity.StudentId
          : string.Equals(c.FirstName, entity.StudentFirstName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.LastName, entity.StudentLastName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.TutorGroup, entity.TutorGroup, StringComparison.OrdinalIgnoreCase));

        if (currentStudent is null)
        {
          await TableService.ChangeTicketStudentAsync(entity, null);
        }
      }

      await TableService.ChangeTicketParentAsync(entity, newParent, currentStudent?.ParentRelationship);
      return Results.NoContent();
    });


    group.MapPut("/tickets/{id:int}/status", async (int id, [FromBody] ChangeStatusPayload payload, HttpContext context) =>
    {
      if (!context.User.IsInRole(AuthConstants.Manager) && !await TableService.TicketExistsAsync(context.User.Identity.Name, id))
        return Results.Forbid();

      var ticket = await TableService.GetTicketAsync(payload.AssigneeEmail, id);
      if (ticket.IsClosed == payload.IsClosed) return Results.NoContent();

      var currentUser = School.Instance.StaffByEmail[context.User.Identity.Name].Name;
      var updated = DateTime.UtcNow;
      var marker = new Message
      {
        AuthorName = currentUser,
        IsEmployee = true,
        Timestamp = updated,
        IsPrivate = true,
        Content = payload.IsClosed ? "#close" : "#reopen"
      };

      ticket.IsClosed = payload.IsClosed;
      var first = ticket.TimeToFirstResponse;
      var average = ticket.AverageAssigneeResponseTime;
      if (ticket.IsClosed)
      {
        var messages = await BlobService.GetMessagesAsync(id);
        messages.Add(marker);
        (first, average) = ResponseTimeCalculator.CalculateForTicket(ticket, messages);
      }

      // Only append the marker once the table has accepted this version of the ticket.
      await TableService.SetLastUpdatedAsync(ticket, updated, false, first, average);
      await BlobService.AppendMessagesAsync(id, marker);
      return Results.Ok(updated);
    });

    group.MapPut("/tickets/{id:int}/title", [Authorize(Roles = AuthConstants.Manager)] async (int id, [FromBody] ChangeTitlePayload payload) =>
    {
      if (string.IsNullOrWhiteSpace(payload?.NewTitle))
        return Results.BadRequest("Ticket title is required.");

      if (payload.NewTitle.Length > 40)
        return Results.BadRequest("Ticket title must be 40 characters or less.");

      await TableService.RenameTicketAsync(payload.AssigneeEmail, id, payload.NewTitle);
      return Results.NoContent();
    });

    group.MapPost("/tickets/{id:int}/message", async (int id, HttpContext context) =>
    {
      if (!context.Request.HasFormContentType)
        return Results.BadRequest("Request must be a form.");

      var form = await context.Request.ReadFormAsync();

      if (!bool.TryParse(form["isPrivate"].ToString(), out var isPrivate))
        return Results.BadRequest("Must specify whether the message is private.");

      var assigneeEmail = form["assigneeEmail"].ToString();
      if (string.IsNullOrWhiteSpace(assigneeEmail))
        return Results.BadRequest("Assignee email is required.");

      var content = form["content"].ToString();
      if (string.IsNullOrWhiteSpace(content))
        return Results.BadRequest("Message content is required.");

      if (content.StartsWith('#', StringComparison.Ordinal))
        return Results.BadRequest("Message content cannot start with a hash (#).");

      foreach (var file in form.Files)
      {
        if (!Attachment.ValidateAttachment(file.FileName, file.Length, out var errorMessage)) return Results.BadRequest(errorMessage);
      }

      if (!context.User.IsInRole(AuthConstants.Manager) && assigneeEmail != context.User.Identity.Name)
        return Results.Forbid();

      var ticket = await TableService.GetTicketAsync(assigneeEmail, id);

      if (ticket.StudentFirstName is null || ticket.ParentName is null || ticket.AssigneeName is null)
        return Results.BadRequest("Ticket must have a student, parent, and assignee before adding a message.");

      var attachments = new List<Attachment>(form.Files.Count);
      var postmarkAttachments = new List<PostmarkMessageAttachment>(form.Files.Count);
      foreach (var file in form.Files)
      {
        using var stream = file.OpenReadStream();
        var blobName = await BlobService.UploadAttachmentAsync(stream, file.FileName);
        attachments.Add(new()
        {
          FileName = file.FileName,
          Url = blobName
        });
        if (isPrivate) continue;
        stream.Position = 0;
        using var memoryStream = new MemoryStream();
        await stream.CopyToAsync(memoryStream);
        var bytes = memoryStream.ToArray();
        postmarkAttachments.Add(new()
        {
          Name = file.FileName,
          Content = Convert.ToBase64String(bytes),
          ContentType = file.ContentType
        });
      }

      var user = School.Instance.StaffByEmail[context.User.Identity.Name].Name;
      if (!isPrivate)
      {
        content = $"Dear {GetSalutation(ticket.ParentName)}\n\n{content}\n\nBest wishes\n\n{GetSalutation(user)}";
      }

      var now = DateTime.UtcNow;
      var message = new Message
      {
        AuthorName = user,
        IsEmployee = true,
        Timestamp = now,
        Content = content,
        IsPrivate = isPrivate,
        Attachments = attachments.Count > 0 ? attachments : null
      };
      var messages = await BlobService.AppendMessagesAsync(id, message);
      var (first, average) = ResponseTimeCalculator.CalculateForTicket(ticket, messages);
      await TableService.SetLastUpdatedAsync(ticket, now, !isPrivate, first, average);

      if (!isPrivate)
      {
        await EmailService.SendParentReplyAsync(id, ticket, message, postmarkAttachments);
      }

      if (message.Attachments is not null)
      {
        foreach (var attachment in message.Attachments)
        {
          attachment.Url = BlobService.GetAttachmentSasUrl(attachment.Url, attachment.FileName);
        }
      }
      return Results.Ok(message);
    });

    group.MapPost("/tickets/{id:int}/suggest", async (int id, [FromBody] AIPayload payload, HttpContext context, CancellationToken ct) =>
    {
      if (string.IsNullOrWhiteSpace(payload?.Guidance))
        return Results.BadRequest("Response guidance is required.");

      if (!context.User.IsInRole(AuthConstants.Manager) && context.User.Identity.Name != payload.AssigneeEmail)
        return Results.Forbid();

      var entity = await TableService.GetTicketAsync(payload.AssigneeEmail, id);
      var studentName = entity?.StudentFirstName;
      if (string.IsNullOrEmpty(studentName))
        return Results.BadRequest("Ticket must be associated with a student.");

      var messages = await BlobService.GetMessagesAsync(id);
      if (messages is null || messages.Count == 0)
        return Results.BadRequest("Ticket must have at least one message.");

      var suggestedReply = await AIService.GenerateReplyAsync(studentName, messages, payload.Guidance, entity.RowKey, ct);
      return Results.Ok(suggestedReply);
    });

    group.MapGet("/tickets/{id:int}/lastupdated", async (int id, HttpContext context) =>
    {
      var user = context.User.IsInRole(AuthConstants.Manager) ? null : context.User.Identity.Name;
      var lastUpdated = await TableService.GetTicketCacheItemAsync(id, user);
      return lastUpdated is null ? Results.NotFound() : Results.Ok(lastUpdated.Value);
    });
  }

  private static void MapExternalPaths(WebApplication app)
  {
    app.MapPut("/api/users", [AllowAnonymous] async (HttpContext context, [FromHeader(Name = "X-Api-Key")] string auth) =>
    {
      if (string.IsNullOrEmpty(School.Instance.SyncApiKey)) return Results.Conflict("An sync API key is not configured.");
      if (auth != School.Instance.SyncApiKey) return Results.Unauthorized();

      if (!context.Request.HasFormContentType) return Results.BadRequest();
      IFormFileCollection formFiles;
      try
      {
        formFiles = (await context.Request.ReadFormAsync(context.RequestAborted)).Files;
      }
      catch (BadHttpRequestException ex)
      {
        return Results.StatusCode(ex.StatusCode);
      }
      catch (InvalidDataException)
      {
        return Results.BadRequest();
      }
      // ASP.NET Core's multipart reader uses plain IOException for these two framing errors.
      catch (IOException ex) when (ex.Message.StartsWith("Unexpected end of Stream,", StringComparison.Ordinal) ||
        ex.Message == "Unexpected data found on the boundary line.")
      {
        return Results.BadRequest();
      }

      if (formFiles.Count != 2) return Results.BadRequest();
      if (formFiles.Any(o => o.Length == 0)) return Results.BadRequest();
      var staffFile = formFiles.FirstOrDefault(o => o.Name == "staff");
      var studentsFile = formFiles.FirstOrDefault(o => o.Name == "students");
      if (staffFile is null || studentsFile is null) return Results.BadRequest();

      var staffCsv = await ReadCsvAsync(staffFile, context.RequestAborted);
      var studentsCsv = await ReadCsvAsync(studentsFile, context.RequestAborted);

      if (!await BlobService.TryUpdateDirectoryAsync(staffCsv, studentsCsv))
        return Results.BadRequest("Invalid staff or students CSV.");
      return Results.NoContent();

      static async Task<string> ReadCsvAsync(IFormFile file, CancellationToken cancellationToken)
      {
        using var reader = new StreamReader(file.OpenReadStream());
        return await reader.ReadToEndAsync(cancellationToken);
      }
    });

    app.MapGet("/block/{entry}", [Authorize(Roles = AuthConstants.Manager)] async (string entry) =>
    {
      if (string.IsNullOrWhiteSpace(entry)) return Results.BadRequest("Blocklist entry is required.");
      var normalisedEntry = entry.Trim().ToLowerInvariant();
      if (!await BlobService.TryAddToBlocklistAsync(normalisedEntry))
        return Results.Content("Cannot block an existing parent email address or domain.", "text/plain");

      return Results.Content($"Blocked: {normalisedEntry}", "text/plain");
    });
  }

  private static string GetSalutation(string addressee)
  {
    if (string.IsNullOrEmpty(addressee)) return "Parent/Carer";
    var tokens = addressee.Split(' ', 3);
    return tokens.Length == 3 && tokens[1].Length == 1 ? $"{tokens[0]} {tokens[2]}" : (tokens.Length >= 2 ? addressee : "Parent/Carer");
  }

}
