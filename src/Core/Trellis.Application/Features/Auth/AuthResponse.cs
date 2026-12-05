namespace Trellis.Application.Features.Auth;

/// <summary>The token pair returned by login, refresh and password change.</summary>
public sealed record AuthTokens(string AccessToken, string RefreshToken, int ExpiresInSeconds);
