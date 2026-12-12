using Trellis.SharedKernel.Messaging;

namespace Trellis.Application.Features.Auth.DisableTwoFactor;

/// <summary>Switches the caller's authenticator off: it and every recovery code go, and every session of the user ends.</summary>
public sealed record DisableTwoFactorCommand : ICommand;
