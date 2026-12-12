using Trellis.Application.Abstractions;
using Trellis.SharedKernel.Messaging;

namespace Trellis.Application.Features.Auth.GetTwoFactorStatus;

/// <summary>Whether the caller's two-factor sign-in is on, how many recovery codes are left, and whether a role of theirs requires it.</summary>
public sealed record GetTwoFactorStatusQuery : IQuery<TwoFactorStatus>;
