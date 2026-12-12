using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using Trellis.Application.Abstractions;
using Trellis.Application.Features.Auth;
using Trellis.Application.Features.Auth.Reauthenticate;
using Trellis.Application.Options;
using Trellis.SharedKernel.Results;
using Xunit;

namespace Trellis.Application.UnitTests.Auth;

/// <summary>
/// The handler asks the port for the caller's own account, names the field of a wrong password, and issues a pair that
/// begins a new chain as a sign-in's does. What the verification decides (lockout, counting) is the port's, held
/// against the database by <c>AuthSecurityTests</c>.
/// </summary>
public sealed class ReauthenticateCommandHandlerTests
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

    public ReauthenticateCommandHandlerTests() => _currentUser.UserId.Returns(User.Id);

    private ReauthenticateCommandHandler CreateHandler() => new(_currentUser, _identity, _tokens, _refreshStore, _time, _options);

    /// <summary>
    /// The pair begins a new chain, as a sign-in's does: the epoch the port read with the password, the handler's clock,
    /// and the methods the port verified, whatever the caller's own session said.
    /// </summary>
    [Fact]
    public async Task A_reauthentication_begins_a_chain_with_what_the_port_verified_at_the_handlers_clock()
    {
        _currentUser.Session.Returns(new CurrentSession(9, Now.AddHours(-3), AuthenticationMethods.Password));
        _identity.ReauthenticateAsync(User.Id, "pw", null, Arg.Any<CancellationToken>())
            .Returns(Result.Success(new VerifiedUser(User, 4, AuthenticationMethods.Password)));
        _tokens.CreateAccessToken(User, Arg.Any<SessionOrigin>(), false).Returns("access-token");
        _tokens.CreateRefreshToken().Returns("refresh-token");
        _tokens.HashRefreshToken("refresh-token").Returns("hashed");
        _time.Advance(TimeSpan.FromMinutes(3));

        AuthTokens tokens = (await CreateHandler().Handle(new ReauthenticateCommand("pw"), TestContext.Current.CancellationToken))
            .ShouldBeSuccess();

        tokens.AccessToken.ShouldBe("access-token");
        tokens.RefreshToken.ShouldBe("refresh-token");
        tokens.ExpiresInSeconds.ShouldBe(15 * 60);
        var expected = new SessionOrigin(4, Now.AddMinutes(3), AuthenticationMethods.Password);
        _tokens.Received(1).CreateAccessToken(User, expected, false);
        await _refreshStore.Received(1).StoreAsync(User.Id, "hashed", Now.AddMinutes(3).AddDays(7), expected, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_wrong_password_is_attributed_to_its_field()
    {
        _identity.ReauthenticateAsync(User.Id, "wrong-pw", null, Arg.Any<CancellationToken>())
            .Returns(Result.Failure<VerifiedUser>(AuthErrors.CurrentPasswordIncorrect));

        Result<AuthTokens> result = await CreateHandler().Handle(new ReauthenticateCommand("wrong-pw"), TestContext.Current.CancellationToken);

        result.Error.ShouldBe(new FieldError(
            nameof(ReauthenticateCommand.Password), AuthErrors.CurrentPasswordIncorrect.Code, AuthErrors.CurrentPasswordIncorrect.Description));
        await NothingWasStoredAsync();
    }

    [Fact]
    public async Task A_locked_account_is_answered_as_the_port_answers_it()
    {
        _identity.ReauthenticateAsync(User.Id, "pw", null, Arg.Any<CancellationToken>())
            .Returns(Result.Failure<VerifiedUser>(AuthErrors.AccountLockedOut));

        Result<AuthTokens> result = await CreateHandler().Handle(new ReauthenticateCommand("pw"), TestContext.Current.CancellationToken);

        result.Error.ShouldBe(AuthErrors.AccountLockedOut);
        await NothingWasStoredAsync();
    }

    [Fact]
    public async Task Without_a_signed_in_caller_nothing_is_asked_of_the_port()
    {
        _currentUser.UserId.Returns((Guid?)null);

        Result<AuthTokens> result = await CreateHandler().Handle(new ReauthenticateCommand("pw"), TestContext.Current.CancellationToken);

        result.Error.ShouldBe(AuthErrors.InvalidCredentials);
        await _identity.DidNotReceiveWithAnyArgs().ReauthenticateAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<SecondFactorProof?>(), Arg.Any<CancellationToken>());
        await NothingWasStoredAsync();
    }

    private async Task NothingWasStoredAsync()
    {
        _tokens.DidNotReceiveWithAnyArgs().CreateAccessToken(default!, default!, default);
        await _refreshStore.DidNotReceiveWithAnyArgs().StoreAsync(
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<SessionOrigin>(), Arg.Any<CancellationToken>());
    }
}
