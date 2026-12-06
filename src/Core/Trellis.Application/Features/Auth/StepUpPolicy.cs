using Trellis.Application.Abstractions;

namespace Trellis.Application.Features.Auth;

/// <summary>
/// The one rule of step-up, shared by the endpoint filter that enforces it and the query that reports it, so the two
/// cannot disagree. "Recent" is a sign-in at most the window ago (<c>Authentication:StepUpMinutes</c>), measured from
/// the instant the session's chain signed in, which a refresh does not renew; an account that has a second factor must
/// have signed in with it (<see cref="AuthenticationMethods.MultipleFactors"/>). A session whose epoch is not the
/// account's began before the account's cut-off and satisfies nothing. A chain whose instant is not known (it began
/// before the instant was recorded) is not recent. Pure: the caller passes the clock's reading.
/// </summary>
public static class StepUpPolicy
{
    public static StepUpStatus Evaluate(CurrentSession session, SessionFacts account, DateTimeOffset now, TimeSpan window)
    {
        bool current = session.Epoch == account.SessionEpoch;
        bool recent = current && IsRecent(session, now, window);
        bool byTwoFactors = recent && session.Methods.HasFlag(AuthenticationMethods.MultipleFactors);
        return new StepUpStatus(
            current,
            RecentSignIn: account.HasSecondFactor ? byTwoFactors : recent,
            SecondFactorIfEnrolled: current && (!account.HasSecondFactor || byTwoFactors));
    }

    /// <summary>
    /// Whether the session's chain signed in within <paramref name="window"/> of <paramref name="now"/>: exactly the
    /// window is recent, and a sign-in an instance with a clock ahead of this one recorded ("from the future") is too.
    /// </summary>
    public static bool IsRecent(CurrentSession session, DateTimeOffset now, TimeSpan window)
        => session.AuthenticatedAtUtc is { } signedInAt && now - signedInAt <= window;
}
