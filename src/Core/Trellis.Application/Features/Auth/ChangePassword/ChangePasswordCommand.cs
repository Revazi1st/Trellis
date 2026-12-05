using Trellis.SharedKernel.Messaging;

namespace Trellis.Application.Features.Auth.ChangePassword;

/// <summary>The signed-in caller's current password and the one to replace it with; answered with a new token pair.</summary>
public sealed record ChangePasswordCommand(string CurrentPassword, string NewPassword) : ICommand<AuthTokens>;
