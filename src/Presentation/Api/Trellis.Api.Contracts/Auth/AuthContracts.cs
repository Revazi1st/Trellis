namespace Trellis.Api.Contracts.Auth;

public sealed record RegisterRequest(string Email, string Password);

public sealed record RegisterResponse(Guid UserId);

/// <summary>
/// A sign-in. An account with an authenticator also sends one of its codes or one unused recovery code; an account
/// without one sends neither.
/// </summary>
public sealed record LoginRequest(string Email, string Password, string? TwoFactorCode = null, string? RecoveryCode = null);

public sealed record RefreshRequest(string RefreshToken);

public sealed record LogoutRequest(string RefreshToken);

public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);

public sealed record TokenResponse(string AccessToken, string RefreshToken, int ExpiresInSeconds);

/// <summary>
/// The signed-in caller's password, sent again to satisfy step-up, with a code from the authenticator or one unused
/// recovery code when the account has an authenticator.
/// </summary>
public sealed record ReauthenticateRequest(string Password, string? TwoFactorCode = null, string? RecoveryCode = null);

/// <summary>
/// What the caller's session satisfies of step-up: a recent sign-in (by the second factor when the account has one),
/// a second factor if one is enrolled, the window in seconds, and the ways this account can step up.
/// </summary>
public sealed record StepUpStatusResponse(bool RecentSignIn, bool SecondFactorIfEnrolled, int MaxAgeSeconds, IReadOnlyList<string> Factors);

/// <summary>Whether the caller's account has an authenticator, how many recovery codes it has left, and whether its role requires one.</summary>
public sealed record TwoFactorStatusResponse(bool Enabled, int RecoveryCodesLeft, bool Required);

/// <summary>A pending authenticator's key: the base32 text to type, and the <c>otpauth://</c> URI a QR code carries.</summary>
public sealed record TwoFactorSetupResponse(string SharedKey, string AuthenticatorUri);

/// <summary>A code from the pending authenticator, with the caller's password, to turn the second factor on.</summary>
public sealed record ConfirmTwoFactorRequest(string Code, string Password);

/// <summary>The new session the confirmation starts (every other one has ended), and the ten recovery codes, shown once.</summary>
public sealed record TwoFactorEnabledResponse(TokenResponse Tokens, IReadOnlyList<string> RecoveryCodes);

/// <summary>The caller's password, to replace every recovery code.</summary>
public sealed record RegenerateRecoveryCodesRequest(string Password);

/// <summary>The ten new recovery codes, shown once; the earlier ones no longer work.</summary>
public sealed record RecoveryCodesResponse(IReadOnlyList<string> RecoveryCodes);
