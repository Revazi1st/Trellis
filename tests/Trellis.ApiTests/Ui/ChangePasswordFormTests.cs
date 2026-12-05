#if (IncludeUI)
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using Shouldly;
using Trellis.Api.Contracts.Auth;
using Trellis.Application.Features.Auth.Login;
using Trellis.UI.Common.Forms;
using Xunit;

namespace Trellis.ApiTests.Ui;

/// <summary>
/// The change-password form restates Application's password limits (AuthInputLimits, internal to Application
/// and so reached here by name), because UI.Common references only the contracts: change a limit and the form
/// that mirrors it fails here, instead of letting the browser accept what the API then refuses. The
/// confirmation is the form's own: compared in the browser, never sent.
/// </summary>
public sealed class ChangePasswordFormTests
{
    [Fact]
    public void The_form_bounds_the_passwords_as_the_validator_does()
    {
        int min = Limit("PasswordMinLength");
        int max = Limit("PasswordMaxLength");

        Attribute<MaxLengthAttribute>(nameof(ChangePasswordForm.CurrentPassword)).Length.ShouldBe(max,
            "the current password is bounded as at sign-in: at most the longest password any account can hold");
        typeof(ChangePasswordForm).GetProperty(nameof(ChangePasswordForm.CurrentPassword)).ShouldNotBeNull()
            .GetCustomAttribute<MinLengthAttribute>().ShouldBeNull("the current password has no minimum: a wrong one is one answer, the API's");
        Attribute<MinLengthAttribute>(nameof(ChangePasswordForm.NewPassword)).Length.ShouldBe(min, "the new password is bounded as at registration");
        Attribute<MaxLengthAttribute>(nameof(ChangePasswordForm.NewPassword)).Length.ShouldBe(max, "the new password is bounded as at registration");
    }

    [Fact]
    public void A_confirmation_that_differs_is_refused_before_any_request()
    {
        var form = new ChangePasswordForm { CurrentPassword = "the-current-one", NewPassword = "the-new-one", ConfirmNewPassword = "the-new-two" };
        List<ValidationResult> results = [];

        Validator.TryValidateObject(form, new ValidationContext(form), results, validateAllProperties: true).ShouldBeFalse();

        ValidationResult refused = results.ShouldHaveSingleItem("only the confirmation is wrong");
        refused.MemberNames.ShouldBe([nameof(ChangePasswordForm.ConfirmNewPassword)], "the message goes under the confirmation's own input");
        refused.ErrorMessage.ShouldBe("The two new passwords do not match.");
    }

    [Fact]
    public void A_new_password_under_the_minimum_is_refused_in_the_form_s_own_words()
    {
        int min = Limit("PasswordMinLength");
        string tooShort = new('n', min - 1);
        var form = new ChangePasswordForm { CurrentPassword = "the-current-one", NewPassword = tooShort, ConfirmNewPassword = tooShort };
        List<ValidationResult> results = [];

        Validator.TryValidateObject(form, new ValidationContext(form), results, validateAllProperties: true).ShouldBeFalse();

        ValidationResult refused = results.ShouldHaveSingleItem("only the new password's length is wrong");
        refused.MemberNames.ShouldBe([nameof(ChangePasswordForm.NewPassword)], "the message goes under the new password's own input");
        refused.ErrorMessage.ShouldBe($"The new password needs at least {min} characters.");
    }

    [Fact]
    public void The_request_carries_both_passwords_and_never_the_confirmation()
    {
        var form = new ChangePasswordForm { CurrentPassword = "the-current-one", NewPassword = "the-new-one", ConfirmNewPassword = "the-new-one" };

        ChangePasswordRequest request = form.ToRequest();

        (request.CurrentPassword == "the-current-one").ShouldBeTrue("the current password is sent as typed");
        (request.NewPassword == "the-new-one").ShouldBeTrue("the new password is sent as typed");
        request.GetType().GetProperties().Select(static property => property.Name)
            .ShouldBe(["CurrentPassword", "NewPassword"], "the request is the contract's two fields: the confirmation stays in the form");
    }

    /// <summary>One of Application's AuthInputLimits, read by name: the type is internal to Application.</summary>
    private static int Limit(string name)
        => (int)typeof(LoginCommand).Assembly
            .GetType("Trellis.Application.Features.Auth.AuthInputLimits").ShouldNotBeNull("AuthInputLimits moved: point this test at the password limits' new home")
            .GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static).ShouldNotBeNull($"AuthInputLimits.{name}")
            .GetRawConstantValue().ShouldNotBeNull();

    private static TAttribute Attribute<TAttribute>(string property)
        where TAttribute : Attribute
        => typeof(ChangePasswordForm).GetProperty(property).ShouldNotBeNull($"{nameof(ChangePasswordForm)}.{property}")
            .GetCustomAttribute<TAttribute>().ShouldNotBeNull($"{nameof(ChangePasswordForm)}.{property} has no {typeof(TAttribute).Name}");
}
#endif
