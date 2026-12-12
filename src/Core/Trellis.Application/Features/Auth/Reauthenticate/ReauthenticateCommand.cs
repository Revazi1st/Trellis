using Trellis.SharedKernel.Messaging;

namespace Trellis.Application.Features.Auth.Reauthenticate;

/// <summary>
/// The signed-in caller's password, sent again to satisfy step-up, with a code from the authenticator app or a recovery
/// code on an account that has one; answered with a fresh token pair, a new session signed in now.
/// </summary>
public sealed record ReauthenticateCommand(string Password, string? TwoFactorCode = null, string? RecoveryCode = null) : ICommand<AuthTokens>;
