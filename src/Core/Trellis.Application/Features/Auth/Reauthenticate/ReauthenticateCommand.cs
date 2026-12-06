using Trellis.SharedKernel.Messaging;

namespace Trellis.Application.Features.Auth.Reauthenticate;

/// <summary>The signed-in caller's password, sent again to satisfy step-up; answered with a fresh token pair, a new session signed in now.</summary>
public sealed record ReauthenticateCommand(string Password) : ICommand<AuthTokens>;
