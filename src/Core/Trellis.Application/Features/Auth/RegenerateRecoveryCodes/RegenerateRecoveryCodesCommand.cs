using Trellis.SharedKernel.Messaging;

namespace Trellis.Application.Features.Auth.RegenerateRecoveryCodes;

/// <summary>The account's password, for ten new recovery codes in place of every old one.</summary>
public sealed record RegenerateRecoveryCodesCommand(string Password) : ICommand<IReadOnlyList<string>>;
