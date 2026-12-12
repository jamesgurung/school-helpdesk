using System.ClientModel;
using System.Net;
using System.Text.Json;
using SchoolHelpdesk.Tests.Infrastructure;

namespace SchoolHelpdesk.Tests.Integration.AI;

[Collection("School state")]
[Trait("Category", "Integration")]
[Trait("Feature", "AI")]
[Trait("Infrastructure", "InProcess")]
public class AIServiceTests
{
  [Fact]
  public async Task GenerateReply_MixedConversation_SendsOnlyPublicHistoryInOrderWithGuidance()
  {
    using var ai = new TestResponsesClient("  “That\u00a0works”\u2014it’s\u200B fine\u2026  ");
    var messages = new List<Message>
    {
      new() { IsEmployee = true, Content = "Called about the bus" },
      new() { IsEmployee = true, IsPrivate = true, Content = "Internal contact number" },
      new() { IsEmployee = false, Content = "Which stop?" },
      new() { IsEmployee = true, Content = "The first one" }
    };

    var reply = await AIService.GenerateReplyAsync("Jamie", messages, "Confirm the time", "42", TestContext.Current.CancellationToken);

    Assert.Equal("\"That works\" \u2013 it's fine...", reply);
    Assert.Equal("test-model", ai.Request.GetProperty("model").GetString());
    Assert.False(ai.Request.GetProperty("store").GetBoolean());
    Assert.Equal("helpdesk-42", ai.Request.GetProperty("user").GetString());
    var user = Assert.Single(ai.Request.GetProperty("input").EnumerateArray(), item => item.GetProperty("role").GetString() == "user");
    var content = user.GetProperty("content");
    var text = content.ValueKind == JsonValueKind.String ? content.GetString() : content[0].GetProperty("text").GetString();
    Assert.Contains("Jamie", text);
    Assert.Contains("Receptionist on behalf of the parent:\n\nCalled about the bus\n\n## Parent:\n\nWhich stop?\n\n## Teacher:\n\nThe first one", text);
    Assert.DoesNotContain("Internal contact number", text);
    Assert.Contains("Confirm the time", text);
  }

  [Theory]
  [InlineData(0)]
  [InlineData(39)]
  [InlineData(40)]
  [InlineData(41)]
  public async Task GenerateTitle_AtLengthBoundary_ReturnsAtMostFortyCharacters(int length)
  {
    var title = new string('a', length);
    using var ai = new TestResponsesClient(title);
    var result = await AIService.GenerateTitleAsync("School bus", "It was late today.", "42");
    Assert.Equal(length <= 40 ? title : title[..37] + "...", result);
  }

  [Theory]
  [InlineData("ALEX FOX", true)]
  [InlineData("Unknown", false)]
  [InlineData(null, false)]
  public async Task InferParent_InferenceResult_ReturnsMatchingParentOrNull(string inferred, bool matches)
  {
    var parent = new Parent { Name = "Alex Fox" };
    using var ai = new TestResponsesClient(JsonSerializer.Serialize(new { parentName = inferred }));

    var result = await AIService.InferParentAsync("From Alex", [parent, new() { Name = "Max Fox" }], "42");

    Assert.Same(matches ? parent : null, result);
  }

  [Fact]
  public async Task InferParent_NoMessageInResponse_LeavesIdentityUnresolved()
  {
    using var ai = new TestResponsesClient(null);

    var result = await AIService.InferParentAsync("Regards", [new() { Name = "Jo Fox" }, new() { Name = "Pat Fox" }], "42");

    Assert.Null(result);
  }

  [Fact]
  public async Task InferParent_QuotedNickname_RecognisesCandidateReturnedByModel()
  {
    var parent = new Parent { Name = "Alex \"Lex\" Fox" };
    using var ai = new TestResponsesClient("""{"parentName":"Alex Lex Fox"}""");

    var result = await AIService.InferParentAsync("From Lex", [parent], "42");

    Assert.Same(parent, result);
  }

  [Fact]
  public async Task InferParent_IdenticalCandidateNamesAfterRemovingQuotes_LeavesIdentityUnresolved()
  {
    using var ai = new TestResponsesClient("""{"parentName":"Alex Lex Fox"}""");

    var result = await AIService.InferParentAsync("From Lex", [new() { Name = "Alex \"Lex\" Fox" }, new() { Name = "Alex Lex Fox" }], "42");

    Assert.Null(result);
  }

  [Fact]
  public async Task InferStudent_QuotedNickname_RecognisesCandidateReturnedByModel()
  {
    var student = new Student { FirstName = "Sam \"Sammy\"", LastName = "Fox", TutorGroup = "8B" };
    using var ai = new TestResponsesClient("""{"studentName":"Sam Sammy Fox 8B"}""");

    var result = await AIService.InferStudentAsync("Science", "Sammy's homework", [student], "42");

    Assert.Same(student, result);
  }

  [Theory]
  [InlineData("SAM FOX 8B", true)]
  [InlineData("Sam Fox", false)]
  [InlineData(null, false)]
  public async Task InferStudent_SiblingsWithSameName_UsesTutorGroupToMatchCandidate(string inferred, bool matches)
  {
    var student = new Student { FirstName = "Sam", LastName = "Fox", TutorGroup = "8B" };
    var sibling = new Student { FirstName = "Sam", LastName = "Fox", TutorGroup = "7A" };
    using var ai = new TestResponsesClient(JsonSerializer.Serialize(new { studentName = inferred }));

    var result = await AIService.InferStudentAsync("Science", "My child in year 8", [sibling, student], "42");

    Assert.Same(matches ? student : null, result);
  }

  [Fact]
  public async Task GenerateReply_ModelRejectsRequest_PropagatesServiceFailure()
  {
    using var ai = new TestResponsesClient("", HttpStatusCode.BadRequest);
    var error = await Assert.ThrowsAnyAsync<ClientResultException>(() =>
      AIService.GenerateReplyAsync("Jamie", [], "Confirm", "42", TestContext.Current.CancellationToken));
    Assert.Equal(400, error.Status);
  }
}
