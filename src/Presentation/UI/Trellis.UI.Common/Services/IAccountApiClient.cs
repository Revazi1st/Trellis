using Trellis.Api.Contracts.Auth;

namespace Trellis.UI.Common.Services;

/// <summary>
/// Typed client for what a signed-in user does to their own account. It carries the bearer, and, like the
/// auth client, no Idempotency-Key: the API stores a keyed request's answer to replay it, and this one's
/// answer is a token pair.
/// </summary>
public interface IAccountApiClient
{
    /// <summary>
    /// Changes the signed-in user's password (<c>POST /auth/change-password</c>). The API revokes every
    /// live refresh token of the user and answers a new pair: hand it to <c>ISessionHost.StartSessionAsync</c>.
    /// </summary>
    Task<ApiResult<TokenResponse>> ChangePasswordAsync(ChangePasswordRequest request, CancellationToken cancellationToken = default);
}
