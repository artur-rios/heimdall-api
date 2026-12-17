using ArturRios.Heimdall.Command.Input;
using ArturRios.Heimdall.Command.Input.Validation;
using ArturRios.Heimdall.Shared.Messages;
using ArturRios.Util.Test.Attributes;

namespace ArturRios.Heimdall.Command.Tests;

// Unit tests for SetScopeEmailLinksCommandValidator: each link, when present, must be an absolute
// http(s) URL that fits its column. The rule is the privacy-notice rule of UpdateScopeCommandValidator,
// including its Unix quirk: "/some/path" parses as an absolute file:// URI there, so the scheme is
// checked and not only the absoluteness.
public class SetScopeEmailLinksCommandValidatorTests
{
    private static readonly string[] s_linkFields = ["verification", "reset", "invitation"];

    private static SetScopeEmailLinksCommand Command(string field, string? url) => field switch
    {
        "verification" => new SetScopeEmailLinksCommand { EmailVerificationUrl = url },
        "reset" => new SetScopeEmailLinksCommand { PasswordResetUrl = url },
        _ => new SetScopeEmailLinksCommand { RegistrationInvitationUrl = url }
    };

    public static TheoryData<string, string> Accepted()
    {
        var data = new TheoryData<string, string>();

        foreach (var field in s_linkFields)
        {
            data.Add(field, "https://app.test/verify-email");
            data.Add(field, "http://localhost:3000/verify-email");
            data.Add(field, "https://app.test/verify-email?lang=en");
        }

        return data;
    }

    public static TheoryData<string, string> Refused()
    {
        var data = new TheoryData<string, string>();

        foreach (var field in s_linkFields)
        {
            data.Add(field, "/unix/path");
            data.Add(field, "relative/page");
            data.Add(field, "file:///etc/passwd");
            data.Add(field, "ftp://app.test/verify");
            data.Add(field, "javascript:alert(1)");
        }

        return data;
    }

    [UnitTheory]
    [MemberData(nameof(Accepted))]
    public void GivenAnAbsoluteHttpOrHttpsUrl_WhenValidated_ThenItIsAccepted(string field, string url)
    {
        var result = new SetScopeEmailLinksCommandValidator().Validate(Command(field, url));

        Assert.True(result.IsValid);
    }

    [UnitTheory]
    [MemberData(nameof(Refused))]
    public void GivenAnUnusableUrl_WhenValidated_ThenEmailLinkInvalid(string field, string url)
    {
        var result = new SetScopeEmailLinksCommandValidator().Validate(Command(field, url));

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.ErrorMessage == ScopeMessages.EmailLinkInvalid);
    }

    [UnitTheory]
    [InlineData("verification")]
    [InlineData("reset")]
    [InlineData("invitation")]
    public void GivenAUrlOfExactlyTheColumnLength_WhenValidated_ThenItIsAccepted(string field)
    {
        var url = "https://app.test/" + new string('a', 2048 - "https://app.test/".Length);

        var result = new SetScopeEmailLinksCommandValidator().Validate(Command(field, url));

        Assert.Equal(2048, url.Length);
        Assert.True(result.IsValid);
    }

    [UnitTheory]
    [InlineData("verification")]
    [InlineData("reset")]
    [InlineData("invitation")]
    public void GivenAUrlOneCharacterOverTheColumn_WhenValidated_ThenEmailLinkInvalid(string field)
    {
        var url = "https://app.test/" + new string('a', 2049 - "https://app.test/".Length);

        var result = new SetScopeEmailLinksCommandValidator().Validate(Command(field, url));

        Assert.Equal(2049, url.Length);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.ErrorMessage == ScopeMessages.EmailLinkInvalid);
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void GivenNoUrl_WhenValidated_ThenItIsAcceptedAsAClear(string? url)
    {
        var result = new SetScopeEmailLinksCommandValidator().Validate(
            new SetScopeEmailLinksCommand
            {
                EmailVerificationUrl = url,
                PasswordResetUrl = url,
                RegistrationInvitationUrl = url
            });

        Assert.True(result.IsValid);
    }

    [UnitFact]
    public void GivenAValidLinkAndAnInvalidOne_WhenValidated_ThenTheCommandIsRefused()
    {
        var result = new SetScopeEmailLinksCommandValidator().Validate(new SetScopeEmailLinksCommand
        {
            EmailVerificationUrl = "https://app.test/verify-email",
            PasswordResetUrl = "/unix/path"
        });

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.ErrorMessage == ScopeMessages.EmailLinkInvalid);
    }

    [UnitTheory]
    [InlineData("not-an-address")]
    [InlineData("a@b.example, c@d.example")]
    [InlineData("Moneta <moneta@mg.example.com>")]
    public void GivenAnInvalidSenderAddress_WhenValidating_ThenTheErrorIsSenderAddressInvalid(string address)
    {
        var result = new SetScopeEmailLinksCommandValidator().Validate(new SetScopeEmailLinksCommand { SenderAddress = address });

        Assert.Contains(result.Errors, e => e.ErrorMessage == "The sender address must be one valid email address.");
    }

    [UnitTheory]
    [InlineData("A\nB")]
    [InlineData("A<B")]
    [InlineData("a@b")]
    [InlineData("A\"B")]
    [InlineData("A\\B")]
    [InlineData("Moneta\u202E")]
    [InlineData("Mon\u200Beta")]
    [InlineData("Mon\u2028eta")]
    [InlineData("\uFEFFMoneta")]
    public void GivenAnInvalidSenderName_WhenValidating_ThenTheErrorIsSenderNameInvalid(string name)
    {
        var result = new SetScopeEmailLinksCommandValidator().Validate(new SetScopeEmailLinksCommand { SenderName = name });

        Assert.Contains(result.Errors,
            e => e.ErrorMessage == "The sender name must be 1 to 64 characters, with no line breaks or invisible characters and none of \" < > @ \\.");
    }

    [UnitFact]
    public void GivenASenderNameOf65Characters_WhenValidating_ThenTheErrorIsSenderNameInvalid()
    {
        var result = new SetScopeEmailLinksCommandValidator().Validate(
            new SetScopeEmailLinksCommand { SenderName = new string('a', 65) });

        Assert.Contains(result.Errors, e => e.ErrorMessage == ScopeMessages.SenderNameInvalid);
    }

    [UnitTheory]
    [InlineData("moneta@mg.example.com", "Moneta Billing")]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("  moneta@mg.example.com ", "  Moneta ")]
    public void GivenAUsableOrClearedSender_WhenValidating_ThenItIsAccepted(string? address, string? name)
    {
        var result = new SetScopeEmailLinksCommandValidator().Validate(
            new SetScopeEmailLinksCommand { SenderAddress = address, SenderName = name });

        Assert.True(result.IsValid);
    }
}
