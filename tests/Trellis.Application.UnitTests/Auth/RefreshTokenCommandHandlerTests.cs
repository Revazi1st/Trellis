using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using Trellis.Application.Abstractions;
using Trellis.Application.Features.Auth;
using Trellis.Application.Features.Auth.RefreshToken;
using Trellis.Application.Options;
using Trellis.SharedKernel.Results;
using Xunit;

namespace Trellis.Application.UnitTests.Auth;

public sealed class RefreshTokenCommandHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly AuthenticatedUser User = new(
        Guid.CreateVersion7(), "member@acme.com", ["invoices:read"], SecondFactorRequired: false, HasSecondFactor: false
#if (UseMultitenancy)
        , "tenant-a"
#endif
        );

    private readonly IIdentityService _identity = Substitute.For<IIdentityService>();
    private readonly ITokenProvider _tokens = Substitute.For<ITokenProvider>();
    private readonly IRefreshTokenStore _refreshStore = Substitute.For<IRefreshTokenStore>();
    private readonly FakeTimeProvider _time = new(Now);
    private readonly AuthTokenOptions _options = new();

    private RefreshTokenCommandHandler CreateHandler() => new(_identity, _tokens, _refreshStore, _time, _options);

    private static readonly SessionOrigin Origin = new(0, Now.AddHours(-1), AuthenticationMethods.Password);

    [Fact]
    public async Task Valid_token_is_consumed_and_a_fresh_pair_is_issued()
    {
        _tokens.HashRefreshToken("presented").Returns("hashed");
        _refreshStore.ConsumeAsync("hashed", Arg.Any<CancellationToken>()).Returns(Result.Success(new ConsumedRefreshToken(User.Id, Origin)));
        _identity.GetUserAsync(User.Id, Arg.Any<CancellationToken>()).Returns(Result.Success(User));
        _tokens.CreateAccessToken(User, Arg.Any<SessionOrigin>(), false).Returns("new-access");
        _tokens.CreateRefreshToken().Returns("new-refresh");
        _tokens.HashRefreshToken("new-refresh").Returns("new-hashed");

        var result = await CreateHandler().Handle(
            new RefreshTokenCommand("presented"), TestContext.Current.CancellationToken);

        result.ShouldBeSuccess();
        result.Value.AccessToken.ShouldBe("new-access");
        await _refreshStore.Received(1).ConsumeAsync("hashed", Arg.Any<CancellationToken>());
        await _refreshStore.Received(1).StoreAsync(User.Id, "new-hashed", Arg.Any<DateTimeOffset>(), Arg.Any<SessionOrigin>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// The new pair carries the consumed token's origin, all of it: not the handler's clock (hours later here), and
    /// nothing read from the account now. A successor saved after a cut-off then carries the epoch the cut-off ended.
    /// </summary>
    [Fact]
    public async Task The_new_token_inherits_the_consumed_tokens_origin()
    {
        var origin = new SessionOrigin(3, Now.AddHours(-5), AuthenticationMethods.Password | AuthenticationMethods.OneTimePassword | AuthenticationMethods.MultipleFactors);
        _tokens.HashRefreshToken("presented").Returns("hashed");
        _refreshStore.ConsumeAsync("hashed", Arg.Any<CancellationToken>()).Returns(Result.Success(new ConsumedRefreshToken(User.Id, origin)));
        _identity.GetUserAsync(User.Id, Arg.Any<CancellationToken>()).Returns(Result.Success(User));
        _tokens.CreateAccessToken(User, Arg.Any<SessionOrigin>(), false).Returns("new-access");
        _tokens.CreateRefreshToken().Returns("new-refresh");
        _tokens.HashRefreshToken("new-refresh").Returns("new-hashed");

        (await CreateHandler().Handle(new RefreshTokenCommand("presented"), TestContext.Current.CancellationToken))
            .ShouldBeSuccess();

        _tokens.Received(1).CreateAccessToken(User, origin, false);
        await _refreshStore.Received(1).StoreAsync(User.Id, "new-hashed", Arg.Any<DateTimeOffset>(), origin, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Invalid_or_consumed_token_is_rejected()
    {
        _tokens.HashRefreshToken(Arg.Any<string>()).Returns("hashed");
        _refreshStore.ConsumeAsync("hashed", Arg.Any<CancellationToken>())
            .Returns(Result.Failure<ConsumedRefreshToken>(AuthErrors.InvalidRefreshToken));

        var result = await CreateHandler().Handle(
            new RefreshTokenCommand("stale"), TestContext.Current.CancellationToken);

        result.Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        await _identity.DidNotReceiveWithAnyArgs().GetUserAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await _refreshStore.DidNotReceiveWithAnyArgs().StoreAsync(
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<SessionOrigin>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_valid_token_whose_user_is_gone_is_the_same_opaque_rejection()
    {
        _tokens.HashRefreshToken(Arg.Any<string>()).Returns("hashed");
        _refreshStore.ConsumeAsync("hashed", Arg.Any<CancellationToken>()).Returns(Result.Success(new ConsumedRefreshToken(User.Id, Origin)));
        _identity.GetUserAsync(User.Id, Arg.Any<CancellationToken>())
            .Returns(Result.Failure<AuthenticatedUser>(Error.NotFound("Auth.UserNotFound", "No such user.")));

        var result = await CreateHandler().Handle(
            new RefreshTokenCommand("orphaned"), TestContext.Current.CancellationToken);

        // Not a 404 naming the user: the caller learns only that the token is no good.
        result.Error.ShouldBe(AuthErrors.InvalidRefreshToken);
        await _refreshStore.DidNotReceiveWithAnyArgs().StoreAsync(
            Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<DateTimeOffset>(), Arg.Any<SessionOrigin>(), Arg.Any<CancellationToken>());
    }
}
