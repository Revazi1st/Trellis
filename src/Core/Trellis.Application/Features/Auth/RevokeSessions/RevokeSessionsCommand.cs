using Trellis.SharedKernel.Messaging;

namespace Trellis.Application.Features.Auth.RevokeSessions;

/// <summary>Signs the current user out everywhere: moves the account's session cut-off, which ends every chain of their refresh tokens, one in flight included.</summary>
public sealed record RevokeSessionsCommand : ICommand;
