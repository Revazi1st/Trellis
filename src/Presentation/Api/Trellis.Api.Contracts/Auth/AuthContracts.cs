namespace Trellis.Api.Contracts.Auth;

public sealed record RegisterRequest(string Email, string Password);

public sealed record RegisterResponse(Guid UserId);

public sealed record LoginRequest(string Email, string Password);

public sealed record RefreshRequest(string RefreshToken);

public sealed record LogoutRequest(string RefreshToken);

public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);

public sealed record TokenResponse(string AccessToken, string RefreshToken, int ExpiresInSeconds);

/// <summary>The signed-in caller's password, sent again to satisfy step-up.</summary>
public sealed record ReauthenticateRequest(string Password);

/// <summary>
/// What the caller's session satisfies of step-up: a recent sign-in (by the second factor when the account has one),
/// a second factor if one is enrolled, the window in seconds, and the ways this account can step up.
/// </summary>
public sealed record StepUpStatusResponse(bool RecentSignIn, bool SecondFactorIfEnrolled, int MaxAgeSeconds, IReadOnlyList<string> Factors);
