using SchoolHelpdesk.Tests.Infrastructure;

namespace SchoolHelpdesk.Tests.Unit.Mail;

[Collection("School state")]
[Trait("Category", "Unit")]
[Trait("Feature", "Mail")]
public class SenderVerificationTests
{
  [Fact]
  public void Validate_MissingHeaders_RejectsUnverifiedMessage()
  {
    var message = InboundMessage.Create();
    message.Headers = null;

    Assert.False(EmailVerificationService.Validate(message));
  }

  [Theory]
  [InlineData(" PASS (relay)", "No", true)]
  [InlineData("pass(relay)", null, true)]
  [InlineData("fail", "No", false)]
  [InlineData("passed", null, false)]
  [InlineData(null, null, false)]
  [InlineData("pass", "YES, score=10", false)]
  public void Validate_RelayAndSpamChecks_RequiresPassingRelayAndNonSpam(string spf, string spamStatus, bool expected)
  {
    var message = InboundMessage.Create();
    message.Headers[0].Value = spf;
    message.Headers.Add(new() { Name = "X-Spam-Status", Value = spamStatus });

    Assert.Equal(expected, EmailVerificationService.Validate(message));
  }

  [Theory]
  [InlineData("DKIM_VALID_AU", true)]
  [InlineData("SPF_PASS, DKIM_VALID_AU, OTHER", true)]
  [InlineData("DKIM_VALID", false)]
  [InlineData(", ,", false)]
  [InlineData("DKIM_VALID_AUX", false)]
  [InlineData(null, false)]
  public void Validate_SpamAssassinResult_RequiresAuthorDomainSignature(string checks, bool expected)
  {
    var message = InboundMessage.Create();
    message.Headers[1].Value = checks;

    Assert.Equal(expected, EmailVerificationService.Validate(message));
  }

  [Theory]
  [InlineData("Microsoft", "compauth=pass", true)]
  [InlineData("Microsoft", "dkim=pass header.d=example.test", false)]
  [InlineData("Google", "compauth=pass", false)]
  [InlineData("Google", "spf=pass smtp.mailfrom=person@EXAMPLE.TEST", true)]
  [InlineData("Google", "spf=fail smtp.mailfrom=person@example.test", false)]
  [InlineData("Google", "spf=pass smtp.mailfrom=person@mail.example.test", false)]
  [InlineData("Google", "dkim=pass (verified) header.d=example.test", true)]
  [InlineData("Google", "dkim=pass header.i=@example.test", true)]
  [InlineData("Google", "dkim=pass header.d=other.test", false)]
  [InlineData("Google", "dmarc=pass", true)]
  [InlineData("Microsoft", "dmarc=pass", true)]
  [InlineData("Google", "dmarc=fail", false)]
  [InlineData("Microsoft", "compauth=fail; dmarc=pass", true)]
  [InlineData("Google", "dkim=fail header.d=example.test; spf=pass smtp.mailfrom=<>", false)]
  [InlineData("Google", "spf=pass smtp.mailfrom=<\"a\\\"@b\"@example.test>", true)]
  [InlineData("Google", "dkim (key (2048\\))) = pass header.s=key header.d=example.test", true)]
  [InlineData("Google", "dkim=pass header.d=\"example.test\"", false)]
  [InlineData("Google", "dkim=pass reason=\"verified; dmarc=pass\" header.d=other.test", false)]
  [InlineData("Google", "spf=fail (ignored; dmarc=pass)", false)]
  [InlineData("Google", "dmarc=pass; spf=fail (unterminated", false)]
  [InlineData("Google", "dmarc=pass; dkim=fail reason=\"unterminated", false)]
  [InlineData("Google", "dmarc=pass)", false)]
  [InlineData("Google", "spf=pass ; dkim=pass @example.test", false)]
  [InlineData("Google", "; dmarc=; spf=pass smtp.mailfrom=person@", false)]
  public void Validate_GatewayResult_AppliesForwardingProviderRules(string provider, string result, bool expected)
  {
    School.Instance = new() { ForwardingProvider = provider };
    var message = InboundMessage.Create();
    message.Headers.RemoveAt(1);
    message.Headers.Add(new() { Name = "Authentication-Results", Value = "gateway; " + result });

    Assert.Equal(expected, EmailVerificationService.Validate(message));
  }

  [Theory]
  [InlineData(null)]
  [InlineData("sender")]
  [InlineData("sender@")]
  public void Validate_MissingSenderDomain_CannotAlignSpfOrDkim(string sender)
  {
    School.Instance = new() { ForwardingProvider = "Google" };
    var message = InboundMessage.Create();
    message.From = sender;
    message.Headers.RemoveAt(1);
    message.Headers.Add(new() { Name = "Authentication-Results", Value = "spf=pass smtp.mailfrom=example.test; dkim=pass header.d=example.test" });

    Assert.False(EmailVerificationService.Validate(message));
  }

  [Fact]
  public void Validate_MultipleGatewayHeaders_UsesFirstResult()
  {
    School.Instance = new() { ForwardingProvider = "Google" };
    var message = InboundMessage.Create();
    message.Headers.RemoveAt(1);
    message.Headers.Add(new() { Name = "Authentication-Results", Value = "gateway; dmarc=fail" });
    message.Headers.Add(new() { Name = "Authentication-Results", Value = "upstream; dmarc=pass" });

    Assert.False(EmailVerificationService.Validate(message));
  }
}
