using System.Security.Cryptography;
using FluentValidation.Results;
using Shouldly;
using Trellis.Application.Features.Auth;
using Trellis.Application.Features.Auth.ChangePassword;
using Trellis.Application.Features.Auth.Login;
using Trellis.Application.Features.Auth.Logout;
using Trellis.Application.Features.Auth.Reauthenticate;
using Trellis.Application.Features.Auth.RefreshToken;
using Trellis.Domain.Common;
using Xunit;

namespace Trellis.Application.UnitTests.Auth;

/// <summary>
/// The shape rules that keep null, empty and oversized auth input away from Identity, the password
/// hasher and the refresh-token hash — each of which turned such input into a 500 before.
/// </summary>
public sealed class AuthCommandValidatorTests
{
    // The validators share the Domain's bound (EmailAddress.MaxLength, 254), which also fits Identity's
    // 256-character columns; a longer accepted address used to fail the INSERT with a 500.
    private static readonly string LongestEmail = new string('a', EmailAddress.MaxLength - "@acme.com".Length) + "@acme.com";

    // The issued format (JwtTokenProvider.CreateRefreshToken): 32 random bytes, base64url without padding.
    private static readonly string IssuedRefreshToken = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [Fact]
    public void Login_ShapedInput_IsValid()
    {
        Validate(new LoginCommand("member@acme.com", "anything at all")).IsValid.ShouldBeTrue();
        Validate(new LoginCommand(LongestEmail, new string('p', 128))).IsValid.ShouldBeTrue();
    }

    [Theory]
    [InlineData(null, "pw", "Email")]
    [InlineData("", "pw", "Email")]
    [InlineData("member@acme.com", null, "Password")]
    [InlineData("member@acme.com", "", "Password")]
    public void Login_MissingField_IsRejected(string? email, string? password, string field)
    {
        ValidationResult result = Validate(new LoginCommand(email!, password!));

        result.IsValid.ShouldBeFalse();
        result.Errors.ShouldContain(error => error.PropertyName == field);
    }

    [Fact]
    public void Login_OversizedInput_IsRejected()
    {
        Validate(new LoginCommand("x" + LongestEmail, "pw")).Errors
            .ShouldContain(static error => error.PropertyName == nameof(LoginCommand.Email));
        Validate(new LoginCommand("member@acme.com", new string('p', 129))).Errors
            .ShouldContain(static error => error.PropertyName == nameof(LoginCommand.Password));
    }

    [Fact]
    public void Login_DoesNotJudgeTheEmailFormat()
    {
        // Login answers 401 for anything that is not an account; a format rule would answer 400 and
        // tell the caller something about how accounts are named.
        Validate(new LoginCommand("not-an-email", "pw")).IsValid.ShouldBeTrue();
    }

    [Fact]
    public void RefreshAndLogout_AcceptTheIssuedTokenFormat()
    {
        IssuedRefreshToken.Length.ShouldBe(43);
        Validate(new RefreshTokenCommand(IssuedRefreshToken)).IsValid.ShouldBeTrue();
        Validate(new LogoutCommand(IssuedRefreshToken)).IsValid.ShouldBeTrue();
        Validate(new RefreshTokenCommand(new string('t', 512))).IsValid.ShouldBeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void RefreshAndLogout_MissingToken_IsRejected(string? token)
    {
        Validate(new RefreshTokenCommand(token!)).IsValid.ShouldBeFalse();
        Validate(new LogoutCommand(token!)).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void RefreshAndLogout_OversizedToken_IsRejected()
    {
        string oversized = new('t', 513);

        Validate(new RefreshTokenCommand(oversized)).IsValid.ShouldBeFalse();
        Validate(new LogoutCommand(oversized)).IsValid.ShouldBeFalse();
    }

    [Fact]
    public void ChangePassword_ShapedInput_IsValid()
    {
        // The current password is bounded as at sign-in, shape only: any non-empty one is checked against the hash.
        Validate(new ChangePasswordCommand("x", new string('n', AuthInputLimits.PasswordMinLength))).IsValid.ShouldBeTrue();
        Validate(new ChangePasswordCommand(
            new string('p', AuthInputLimits.PasswordMaxLength),
            new string('n', AuthInputLimits.PasswordMaxLength))).IsValid.ShouldBeTrue();
        Validate(new ChangePasswordCommand("pw", new string('n', AuthInputLimits.PasswordMinLength))).IsValid.ShouldBeTrue();
    }

    [Theory]
    [InlineData(null, "new-password", "CurrentPassword")]
    [InlineData("", "new-password", "CurrentPassword")]
    [InlineData("pw", null, "NewPassword")]
    [InlineData("pw", "", "NewPassword")]
    public void ChangePassword_MissingField_IsRejected(string? current, string? next, string field)
    {
        ValidationResult result = Validate(new ChangePasswordCommand(current!, next!));

        result.IsValid.ShouldBeFalse();
        result.Errors.ShouldContain(error => error.PropertyName == field);
    }

    [Fact]
    public void ChangePassword_OutOfBounds_IsRejected()
    {
        // As at sign-in for the current one, as at registration for the new one.
        Validate(new ChangePasswordCommand(new string('p', AuthInputLimits.PasswordMaxLength + 1), "new-password")).Errors
            .ShouldContain(static error => error.PropertyName == nameof(ChangePasswordCommand.CurrentPassword));
        Validate(new ChangePasswordCommand("pw", new string('n', AuthInputLimits.PasswordMinLength - 1))).Errors
            .ShouldContain(static error => error.PropertyName == nameof(ChangePasswordCommand.NewPassword));
        Validate(new ChangePasswordCommand("pw", new string('n', AuthInputLimits.PasswordMaxLength + 1))).Errors
            .ShouldContain(static error => error.PropertyName == nameof(ChangePasswordCommand.NewPassword));
    }

    [Fact]
    public void Reauthenticate_IsBoundedAsASignIn()
    {
        // A password of any shape up to the sign-in's bound; empty and one character more are refused at the field.
        Validate(new ReauthenticateCommand("x")).IsValid.ShouldBeTrue();
        Validate(new ReauthenticateCommand(new string('p', AuthInputLimits.PasswordMaxLength))).IsValid.ShouldBeTrue();
        Validate(new ReauthenticateCommand(null!)).Errors.ShouldContain(static error => error.PropertyName == nameof(ReauthenticateCommand.Password));
        Validate(new ReauthenticateCommand("")).Errors.ShouldContain(static error => error.PropertyName == nameof(ReauthenticateCommand.Password));
        Validate(new ReauthenticateCommand(new string('p', AuthInputLimits.PasswordMaxLength + 1))).Errors
            .ShouldContain(static error => error.PropertyName == nameof(ReauthenticateCommand.Password));
    }

    private static ValidationResult Validate(LoginCommand command) => new LoginCommandValidator().Validate(command);

    private static ValidationResult Validate(RefreshTokenCommand command) => new RefreshTokenCommandValidator().Validate(command);

    private static ValidationResult Validate(LogoutCommand command) => new LogoutCommandValidator().Validate(command);

    private static ValidationResult Validate(ChangePasswordCommand command) => new ChangePasswordCommandValidator().Validate(command);

    private static ValidationResult Validate(ReauthenticateCommand command) => new ReauthenticateCommandValidator().Validate(command);
}
