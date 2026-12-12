using Trellis.Application.Abstractions;
using Trellis.SharedKernel.Messaging;

namespace Trellis.Application.Features.Auth.SetUpTwoFactor;

/// <summary>A new authenticator key for the caller, pending until a code and the password confirm it.</summary>
public sealed record SetUpTwoFactorCommand : ICommand<TwoFactorSetup>;
