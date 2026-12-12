using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using Trellis.Application.Abstractions;
using Trellis.Application.Features.Auth;
using Trellis.Application.Options;
using Trellis.SharedKernel.Results;
using Xunit;

namespace Trellis.Application.UnitTests.Auth;

/// <summary>
/// D28 at the one mint: a user a role of whom requires a second factor gets an access token with no permission and
/// <c>second_factor_required</c> unless the chain signed in with two factors and the account still has one. Every other
/// user is minted as before, with the permissions the port answered.
/// </summary>
public sealed class TokenIssuerTests
{
    private const AuthenticationMethods Password = AuthenticationMethods.Password;
    private const AuthenticationMethods TwoFactors =
        AuthenticationMethods.Password | AuthenticationMethods.OneTimePassword | AuthenticationMethods.MultipleFactors;

    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    private readonly ITokenProvider _tokens = Substitute.For<ITokenProvider>();
    private readonly IRefreshTokenStore _refreshStore = Substitute.For<IRefreshTokenStore>();

    /// <summary>
    /// The matrix: (required, has a factor, the chain's methods) → pending. Only a required user whose chain lacks
    /// MultipleFactors, or whose account no longer has a factor, is pending.
    /// </summary>
    [Theory]
    [InlineData(false, false, Password, false)]
    [InlineData(false, true, Password, false)]
    [InlineData(false, true, TwoFactors, false)]
    [InlineData(true, false, Password, true)]
    [InlineData(true, true, Password, true)]
    [InlineData(true, false, TwoFactors, true)]
    [InlineData(true, true, TwoFactors, false)]
    public void A_factor_is_pending_only_for_a_required_user_without_two_factors(
        bool required, bool hasFactor, AuthenticationMethods methods, bool pending)
        => TokenIssuer.SecondFactorPending(User(required, hasFactor), Origin(methods)).ShouldBe(pending);

    [Fact]
    public async Task A_pending_user_is_minted_with_no_permission_and_the_flag()
    {
        AuthenticatedUser user = User(required: true, hasFactor: false);
        _tokens.CreateRefreshToken().Returns("refresh");

        (await IssueAsync(user, Origin(Password))).ShouldBeSuccess();

        _tokens.Received(1).CreateAccessToken(
            Arg.Is<AuthenticatedUser>(u => u.Id == user.Id && u.Permissions.Count == 0), Arg.Any<SessionOrigin>(), true);
    }

    [Fact]
    public async Task A_user_who_signed_in_with_both_proofs_is_minted_with_the_permissions_and_no_flag()
    {
        AuthenticatedUser user = User(required: true, hasFactor: true);
        _tokens.CreateRefreshToken().Returns("refresh");

        (await IssueAsync(user, Origin(TwoFactors))).ShouldBeSuccess();

        _tokens.Received(1).CreateAccessToken(user, Arg.Any<SessionOrigin>(), false);
    }

    private Task<Result<AuthTokens>> IssueAsync(AuthenticatedUser user, SessionOrigin origin)
        => TokenIssuer.IssueAsync(
            user, origin, _tokens, _refreshStore, new FakeTimeProvider(Now),
            new AuthTokenOptions { AccessTokenMinutes = 15, RefreshTokenDays = 7 }, TestContext.Current.CancellationToken);

    private static SessionOrigin Origin(AuthenticationMethods methods) => new(0, Now, methods);

    private static AuthenticatedUser User(bool required, bool hasFactor) => new(
        Guid.CreateVersion7(), "admin@acme.com", ["invoices:read", "invoices:write"], SecondFactorRequired: required, HasSecondFactor: hasFactor
#if (UseMultitenancy)
        , "tenant-a"
#endif
        );
}
