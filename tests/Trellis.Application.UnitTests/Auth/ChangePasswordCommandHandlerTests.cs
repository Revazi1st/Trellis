using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using Trellis.Application.Abstractions;
using Trellis.Application.Features.Auth;
using Trellis.Application.Features.Auth.ChangePassword;
using Trellis.Application.Options;
using Trellis.SharedKernel.Results;
using Xunit;

namespace Trellis.Application.UnitTests.Auth;

/// <summary>
/// The handler asks the port, names the field of each of its two validation errors, and issues the pair only
/// after the port has changed the password. Everything the change itself decides (lockout, counting, the
/// rules, the transaction) is the port's, held against the database by <c>PasswordChangeTests</c>.
/// </summary>
public sealed class ChangePasswordCommandHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly AuthenticatedUser User = new(
        Guid.CreateVersion7(), "member@acme.com", ["invoices:read"], SecondFactorRequired: false, HasSecondFactor: false
#if (UseMultitenancy)
        , "tenant-a"
#endif
        );

    private readonly ICurrentUser _currentUser = Substitute.For<ICurrentUser>();
    private readonly IIdentityService _identity = Substitute.For<IIdentityService>();
    private readonly ITokenProvider _tokens = Substitute.For<ITokenProvider>();
    private readonly IRefreshTokenStore _refreshStore = Substitute.For<IRefreshTokenStore>();
    private readonly FakeTimeProvider _time = new(Now);
    private readonly AuthTokenOptions _options = new() { AccessTokenMinutes = 15, RefreshTokenDays = 7 };

    public ChangePasswordCommandHandlerTests() => _currentUser.UserId.Returns(User.Id);

    private ChangePasswordCommandHandler CreateHandler() => new(_currentUser, _identity, _tokens, _refreshStore, _time, _options);

    [Fact]
    public async Task Without_a_signed_in_caller_nothing_is_asked_of_the_port()
    {
        _currentUser.UserId.Returns((Guid?)null);

        Result<AuthTokens> result = await CreateHandler().Handle(
            new ChangePasswordCommand("old-pw", "new-pw"), TestContext.Current.CancellationToken);

        result.Error.ShouldBe(AuthErrors.InvalidCredentials);
        await _identity.DidNotReceiveWithAnyArgs().ChangePasswordAsync(
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await NothingWasStoredAsync();
    }

    [Fact]
    public async Task A_wrong_current_password_is_attributed_to_its_field()
    {
        PortAnswers(AuthErrors.CurrentPasswordIncorrect);

        Result<AuthTokens> result = await CreateHandler().Handle(
            new ChangePasswordCommand("wrong-pw", "new-pw"), TestContext.Current.CancellationToken);

        result.Error.ShouldBe(new FieldError(
            nameof(ChangePasswordCommand.CurrentPassword), AuthErrors.CurrentPasswordIncorrect.Code, AuthErrors.CurrentPasswordIncorrect.Description));
        await NothingWasStoredAsync();
    }

    [Fact]
    public async Task A_rejected_new_password_is_attributed_to_its_field_with_the_rules_that_failed()
    {
        // The port puts the rules that failed in the description; the handler moves the error by its code and keeps them.
        const string rules = "The password must contain a digit. The password must contain an upper-case letter.";
        PortAnswers(AuthErrors.PasswordRejected with { Description = rules });

        Result<AuthTokens> result = await CreateHandler().Handle(
            new ChangePasswordCommand("old-pw", "weakling"), TestContext.Current.CancellationToken);

        result.Error.ShouldBe(new FieldError(nameof(ChangePasswordCommand.NewPassword), AuthErrors.PasswordRejected.Code, rules));
        await NothingWasStoredAsync();
    }

    [Fact]
    public async Task A_lockout_passes_through_as_it_is()
    {
        PortAnswers(AuthErrors.AccountLockedOut);

        Result<AuthTokens> result = await CreateHandler().Handle(
            new ChangePasswordCommand("old-pw", "new-pw"), TestContext.Current.CancellationToken);

        // A 403 about the account, not a field of the form.
        result.Error.ShouldBe(AuthErrors.AccountLockedOut);
        result.Error.ShouldNotBeOfType<FieldError>();
        await NothingWasStoredAsync();
    }

    [Fact]
    public async Task A_changed_password_issues_a_pair_for_the_user_after_the_port_returned()
    {
        _identity.ChangePasswordAsync(User.Id, "old-pw", "new-pw", Arg.Any<CancellationToken>())
            .Returns(Result.Success(new VerifiedUser(User, 6, AuthenticationMethods.Password)));
        _tokens.CreateAccessToken(User, Arg.Any<SessionOrigin>(), false).Returns("access-token");
        _tokens.CreateRefreshToken().Returns("refresh-token");
        _tokens.HashRefreshToken("refresh-token").Returns("hashed");

        Result<AuthTokens> result = await CreateHandler().Handle(
            new ChangePasswordCommand("old-pw", "new-pw"), TestContext.Current.CancellationToken);

        AuthTokens pair = result.ShouldBeSuccess();
        pair.AccessToken.ShouldBe("access-token");
        pair.RefreshToken.ShouldBe("refresh-token");
        pair.ExpiresInSeconds.ShouldBe(15 * 60);

        // A sign-in by the password just verified, at the epoch the change's own cut-off answered and the handler's clock.
        var origin = new SessionOrigin(6, Now, AuthenticationMethods.Password);
        _tokens.Received(1).CreateAccessToken(User, origin, false);
        await _refreshStore.Received(1).StoreAsync(User.Id, "hashed", Now.AddDays(7), origin, Arg.Any<CancellationToken>());

        // The port moves the account's cut-off, so the token this pair carries is stored after it returned.
        Received.InOrder(() =>
        {
            _ = _identity.ChangePasswordAsync(User.Id, "old-pw", "new-pw", Arg.Any<CancellationToken>());   // the order is the assertion
            _ = _refreshStore.StoreAsync(User.Id, "hashed", Now.AddDays(7), origin, Arg.Any<CancellationToken>());
        });
    }

    private void PortAnswers(Error error)
        => _identity.ChangePasswordAsync(User.Id, Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure<VerifiedUser>(error));

    private async Task NothingWasStoredAsync()
    {
        _tokens.DidNotReceiveWithAnyArgs().CreateAccessToken(default!, default!, default);
        await _refreshStore.DidNotReceiveWithAnyArgs().StoreAsync(
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<SessionOrigin>(), Arg.Any<CancellationToken>());
    }
}
