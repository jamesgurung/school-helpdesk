using System.Text;
using Azure;
using Microsoft.AspNetCore.WebUtilities;
using SchoolHelpdesk.Tests.Infrastructure;

namespace SchoolHelpdesk.Tests.Integration.Conversations;

[Collection("School state")]
[Trait("Category", "Integration")]
[Trait("Feature", "Conversations")]
[Trait("Infrastructure", "InProcess")]
public class ConversationStorageTests
{
  private readonly TestStorage storage = new();

  [Fact]
  public async Task AppendMessages_ExistingConversation_PreservesOrderAndOriginalContent()
  {
    await BlobService.CreateConversationAsync(12, new Message { Content = "Question", AuthorName = "Parent" });

    var messages = await BlobService.AppendMessagesAsync(12, new Message { Content = "Assigned", IsPrivate = true },
      new Message { Content = "Response", IsEmployee = true });

    Assert.Equal(["Question", "Assigned", "Response"], messages.Select(m => m.Content));
    var saved = await BlobService.GetMessagesAsync(12);
    Assert.Equal("Parent", saved[0].AuthorName);
    Assert.True(saved[1].IsPrivate);
    Assert.True(saved[2].IsEmployee);
  }

  [Fact]
  public async Task GetMessages_WithAttachment_SignsReadOnlyUrlWithoutPersistingSignature()
  {
    const string fileName = "class notes.txt";
    using var stream = new MemoryStream(Encoding.UTF8.GetBytes("Test notes"));
    var blobName = await BlobService.UploadAttachmentAsync(stream, fileName);
    await BlobService.CreateConversationAsync(3, new Message { Attachments = [new() { FileName = fileName, Url = blobName }] });

    var attachment = Assert.Single(Assert.Single(await BlobService.GetMessagesAsync(3)).Attachments);
    var uri = new Uri(attachment.Url);
    var query = QueryHelpers.ParseQuery(uri.Query);

    Assert.Equal("Test notes", storage.GetBlob("attachments", blobName));
    Assert.Equal(".txt", Path.GetExtension(blobName));
    Assert.Equal($"/attachments/{blobName}", uri.AbsolutePath);
    Assert.Equal("https", uri.Scheme);
    Assert.Equal("r", query["sp"].ToString());
    Assert.Equal("https", query["spr"].ToString());
    Assert.Contains(fileName, query["rscd"].ToString(), StringComparison.Ordinal);
    Assert.False(string.IsNullOrEmpty(query["sig"]));
    Assert.DoesNotContain("sig=", storage.GetBlob("messages", "000003.json"), StringComparison.Ordinal);
  }

  [Fact]
  public async Task CreateConversation_ExistingTicket_RejectsOverwriteAndKeepsConversation()
  {
    await BlobService.CreateConversationAsync(5, new Message { Content = "Original" });

    var error = await Assert.ThrowsAsync<RequestFailedException>(() => BlobService.CreateConversationAsync(5, new Message { Content = "Replacement" }));

    Assert.Equal(409, error.Status);
    Assert.Equal("Original", Assert.Single(await BlobService.GetMessagesAsync(5)).Content);
  }

  [Fact]
  public async Task AppendMessages_MissingTicket_PropagatesMissingConversation()
  {
    var error = await Assert.ThrowsAsync<RequestFailedException>(() => BlobService.AppendMessagesAsync(17, new Message { Content = "Update" }));

    Assert.Equal(404, error.Status);
  }
}
