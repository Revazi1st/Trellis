using Shouldly;
using Trellis.Application.Abstractions;
using Trellis.Application.Features.Auth;
using Xunit;

namespace Trellis.Application.UnitTests.Auth;

/// <summary>
/// Every cell of the step-up rule: the window measured from the chain's sign-in (exactly the window is recent, one
/// second more is not, no instant is not), the epoch (a session from before the account's cut-off satisfies nothing),
/// and the second factor (an account that has one turns both verdicts on <c>mfa</c>).
/// </summary>
public sealed class StepUpPolicyTests
{
    private const AuthenticationMethods ByPassword = AuthenticationMethods.Password;
    private const AuthenticationMethods ByTwoFactors =
        AuthenticationMethods.Password | AuthenticationMethods.OneTimePassword | AuthenticationMethods.MultipleFactors;

    private static readonly DateTimeOffset Now = new(2026, 7, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    [Theory]
    // No second factor on the account: recency alone.
    [InlineData("fresh password sign-in", false, 4, 4, ByPassword, 0, true, true, true)]
    [InlineData("exactly the window", false, 4, 4, ByPassword, 600, true, true, true)]
    [InlineData("one second more than the window", false, 4, 4, ByPassword, 601, true, false, true)]
    [InlineData("no instant (a chain from before it was recorded)", false, 4, 4, ByPassword, null, true, false, true)]
    [InlineData("a sign-in from the future (a clock ahead)", false, 4, 4, ByPassword, -30, true, true, true)]
    [InlineData("an earlier epoch", false, 4, 3, ByPassword, 0, false, false, false)]
    [InlineData("a later epoch", false, 4, 5, ByPassword, 0, false, false, false)]
    // A second factor on the account: recency with mfa.
    [InlineData("second factor: fresh password sign-in", true, 4, 4, ByPassword, 0, true, false, false)]
    [InlineData("second factor: fresh sign-in with both", true, 4, 4, ByTwoFactors, 0, true, true, true)]
    [InlineData("second factor: both, exactly the window", true, 4, 4, ByTwoFactors, 600, true, true, true)]
    [InlineData("second factor: both, one second more", true, 4, 4, ByTwoFactors, 601, true, false, false)]
    [InlineData("second factor: both, no instant", true, 4, 4, ByTwoFactors, null, true, false, false)]
    [InlineData("second factor: both, an earlier epoch", true, 4, 3, ByTwoFactors, 0, false, false, false)]
    public void Each_cell_of_the_rule(
        string cell,
        bool accountHasSecondFactor,
        int accountEpoch,
        int sessionEpoch,
        AuthenticationMethods methods,
        int? secondsSinceSignIn,
        bool current,
        bool recentSignIn,
        bool secondFactorIfEnrolled)
    {
        var session = new CurrentSession(
            sessionEpoch,
            secondsSinceSignIn is { } seconds ? Now.AddSeconds(-seconds) : null,
            methods);

        StepUpStatus status = StepUpPolicy.Evaluate(session, new SessionFacts(accountEpoch, accountHasSecondFactor), Now, Window);

        status.ShouldBe(new StepUpStatus(current, recentSignIn, secondFactorIfEnrolled), cell);
    }
}
