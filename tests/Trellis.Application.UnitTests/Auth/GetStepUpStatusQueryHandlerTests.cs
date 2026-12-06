using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using Trellis.Application.Abstractions;
using Trellis.Application.Features.Auth;
using Trellis.Application.Features.Auth.GetStepUpStatus;
using Trellis.Application.Options;
using Xunit;

namespace Trellis.Application.UnitTests.Auth;

/// <summary>
/// The status reports the policy's verdicts for the caller's session against the account as it stands, the window in
/// seconds from the option, and the password as the one way to step up. A caller the endpoint filter would have
/// refused is the sign-in's refusal here, never the catalogue's unauthenticated code, which Application cannot name.
/// </summary>
public sealed class GetStepUpStatusQueryHandlerTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid UserId = Guid.CreateVersion7();

    private readonly ICurrentUser _currentUser = Substitute.For<ICurrentUser>();
    private readonly IIdentityService _identity = Substitute.For<IIdentityService>();
    private readonly FakeTimeProvider _time = new(Now);
    private readonly AuthTokenOptions _options = new() { StepUpMinutes = 7 };

    public GetStepUpStatusQueryHandlerTests() => _currentUser.UserId.Returns(UserId);

    private GetStepUpStatusQueryHandler CreateHandler() => new(_currentUser, _identity, _time, _options);

    [Fact]
    public async Task A_fresh_password_session_satisfies_both_on_an_account_without_a_second_factor()
    {
        _currentUser.Session.Returns(new CurrentSession(2, Now.AddMinutes(-7), AuthenticationMethods.Password));
        _identity.GetSessionFactsAsync(UserId, Arg.Any<CancellationToken>()).Returns(new SessionFacts(2, HasSecondFactor: false));

        StepUpStatusResult status = (await CreateHandler().Handle(new GetStepUpStatusQuery(), TestContext.Current.CancellationToken))
            .ShouldBeSuccess();

        status.Status.ShouldBe(new StepUpStatus(Current: true, RecentSignIn: true, SecondFactorIfEnrolled: true));
        status.MaxAgeSeconds.ShouldBe(7 * 60);
        status.Factors.ShouldBe(["password"]);
    }

    [Fact]
    public async Task An_old_sign_in_and_a_sign_in_without_the_accounts_factor_are_reported_as_the_filter_decides()
    {
        _currentUser.Session.Returns(new CurrentSession(2, Now.AddMinutes(-7).AddSeconds(-1), AuthenticationMethods.Password));
        _identity.GetSessionFactsAsync(UserId, Arg.Any<CancellationToken>()).Returns(new SessionFacts(2, HasSecondFactor: false));
        (await CreateHandler().Handle(new GetStepUpStatusQuery(), TestContext.Current.CancellationToken)).ShouldBeSuccess()
            .Status.ShouldBe(new StepUpStatus(Current: true, RecentSignIn: false, SecondFactorIfEnrolled: true));

        _currentUser.Session.Returns(new CurrentSession(2, Now, AuthenticationMethods.Password));
        _identity.GetSessionFactsAsync(UserId, Arg.Any<CancellationToken>()).Returns(new SessionFacts(2, HasSecondFactor: true));
        (await CreateHandler().Handle(new GetStepUpStatusQuery(), TestContext.Current.CancellationToken)).ShouldBeSuccess()
            .Status.ShouldBe(new StepUpStatus(Current: true, RecentSignIn: false, SecondFactorIfEnrolled: false));
    }

    [Fact]
    public async Task A_caller_the_filter_refuses_is_the_sign_ins_refusal_here()
    {
        // No session at all.
        _currentUser.Session.Returns((CurrentSession?)null);
        (await CreateHandler().Handle(new GetStepUpStatusQuery(), TestContext.Current.CancellationToken)).Error.ShouldBe(AuthErrors.InvalidCredentials);

        // No such account.
        _currentUser.Session.Returns(new CurrentSession(2, Now, AuthenticationMethods.Password));
        _identity.GetSessionFactsAsync(UserId, Arg.Any<CancellationToken>()).Returns((SessionFacts?)null);
        (await CreateHandler().Handle(new GetStepUpStatusQuery(), TestContext.Current.CancellationToken)).Error.ShouldBe(AuthErrors.InvalidCredentials);

        // A session from before the account's cut-off.
        _identity.GetSessionFactsAsync(UserId, Arg.Any<CancellationToken>()).Returns(new SessionFacts(3, HasSecondFactor: false));
        (await CreateHandler().Handle(new GetStepUpStatusQuery(), TestContext.Current.CancellationToken)).Error.ShouldBe(AuthErrors.InvalidCredentials);

        // No caller.
        _currentUser.UserId.Returns((Guid?)null);
        (await CreateHandler().Handle(new GetStepUpStatusQuery(), TestContext.Current.CancellationToken)).Error.ShouldBe(AuthErrors.InvalidCredentials);
    }
}
