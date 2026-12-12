namespace Trellis.UI.Common.Auth;

/// <summary>
/// What a form behind <see cref="StepUpGate"/> needs of the session, as the API's step-up filter asks it (<c>GET
/// /auth/step-up</c> answers both): a sign-in within the window, made with the second factor when the account has one;
/// or only the second factor, when the account has one.
/// </summary>
public enum StepUpNeed
{
    /// <summary>A recent sign-in: sign-out everywhere and the two-factor settings.</summary>
    RecentSignIn,

    /// <summary>
    /// The second factor if one is enrolled: a sign-in made with it within the window, as for <see cref="RecentSignIn"/>;
    /// an account without one needs only a session that is still current. The password change.
    /// </summary>
    SecondFactorIfEnrolled,
}
