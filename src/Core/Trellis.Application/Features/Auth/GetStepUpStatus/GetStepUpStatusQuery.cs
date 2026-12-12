using Trellis.SharedKernel.Messaging;

namespace Trellis.Application.Features.Auth.GetStepUpStatus;

/// <summary>What the caller's session satisfies of step-up, so a client can ask before it shows a form.</summary>
public sealed record GetStepUpStatusQuery : IQuery<StepUpStatusResult>;

/// <summary>
/// The verdicts of <see cref="StepUpPolicy"/> for the caller's session, the window in seconds, and the ways this
/// account can step up: <c>password</c> without a second factor, <c>totp</c> (the password and a code) with an
/// authenticator.
/// </summary>
public sealed record StepUpStatusResult(StepUpStatus Status, int MaxAgeSeconds, IReadOnlyList<string> Factors);
