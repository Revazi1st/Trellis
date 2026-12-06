namespace Trellis.Application.Features.Auth;

/// <summary>
/// What a session satisfies of step-up, as <see cref="StepUpPolicy"/> decides it: whether its chain began under the
/// account's current session epoch (a token from before a cut-off satisfies nothing), and the verdict for each
/// requirement an endpoint can ask for.
/// </summary>
/// <param name="Current">The session's epoch is the account's: its chain did not begin before the account's cut-off.</param>
/// <param name="RecentSignIn">
/// The chain signed in within the window and, when the account has a second factor, with it: what a sign-out
/// everywhere asks for.
/// </param>
/// <param name="SecondFactorIfEnrolled">
/// The account has no second factor, or the chain signed in within the window with it: what a change that carries the
/// password in its own body asks for.
/// </param>
public sealed record StepUpStatus(bool Current, bool RecentSignIn, bool SecondFactorIfEnrolled);
