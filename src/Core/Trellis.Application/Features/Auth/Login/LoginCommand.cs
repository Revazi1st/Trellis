using Trellis.SharedKernel.Messaging;

namespace Trellis.Application.Features.Auth.Login;

/// <summary>
/// A sign-in: the e-mail and the password, and on an account with an authenticator a code from the app or a recovery
/// code (the same request sent again with one of them, after <c>Auth.SecondFactorRequired</c>).
/// </summary>
public sealed record LoginCommand(string Email, string Password, string? TwoFactorCode = null, string? RecoveryCode = null) : ICommand<AuthTokens>;
