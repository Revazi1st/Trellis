using Trellis.SharedKernel.Messaging;

namespace Trellis.Application.Features.Auth.ConfirmTwoFactor;

/// <summary>A code of the pending authenticator key and the account's password: the factor is on after both.</summary>
public sealed record ConfirmTwoFactorCommand(string Code, string Password) : ICommand<TwoFactorEnabledResult>;

/// <summary>The pair that keeps the caller signed in after the cut-off, and the ten recovery codes, shown once.</summary>
public sealed record TwoFactorEnabledResult(AuthTokens Tokens, IReadOnlyList<string> RecoveryCodes);
