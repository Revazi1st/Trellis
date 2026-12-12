using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Trellis.Application.Abstractions;
using Trellis.Application.Authorization;
using Trellis.Application.Options;

namespace Trellis.Infrastructure.Authentication;

/// <summary>
/// Mints HMAC-SHA256 access tokens carrying the user's permissions as "permission" claims and what the chain's
/// origin says of its sign-in (<c>auth_time</c>, <c>amr</c>, <c>session_epoch</c>), plus opaque, high-entropy
/// refresh tokens (only their SHA-256 hash is ever persisted). <c>second_factor_required</c> is written when the one mint
/// (<c>TokenIssuer</c>) says a second factor is pending.
/// </summary>
internal sealed class JwtTokenProvider(TimeProvider timeProvider, AuthTokenOptions options) : ITokenProvider
{
    private readonly SigningCredentials _signingCredentials = new(
        new SymmetricSecurityKey(Encoding.UTF8.GetBytes(options.SigningKey)),
        SecurityAlgorithms.HmacSha256);

    public string CreateAccessToken(AuthenticatedUser user, SessionOrigin origin, bool secondFactorPending)
    {
        DateTime now = timeProvider.GetUtcNow().UtcDateTime;

        List<Claim> claims =
        [
            new(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(JwtRegisteredClaimNames.Email, user.Email),
            new(ClaimTypes.Name, user.Email),
            new(JwtRegisteredClaimNames.Jti, Guid.CreateVersion7().ToString()),
#if (UseMultitenancy)
            // The tenant travels ONLY here. The resolver trusts this claim and nothing else (ADR-0022).
            new(ITenantContext.ClaimType, user.TenantId),
#endif
            .. user.Permissions.Select(permission => new Claim(AuthClaims.Permission, permission)),
        ];

        // When, how and under which epoch the chain signed in. Through the descriptor's claims, which keep a value's
        // JSON type: a single Claim of a type is written as a string, and RFC 8176 defines amr as an array of strings.
        Dictionary<string, object> session = new(StringComparer.Ordinal)
        {
            [AuthClaims.AuthenticationMethods] = AuthClaims.NamesOf(origin.Methods).ToArray(),
            [AuthClaims.SessionEpoch] = origin.Epoch,
        };
        if (origin.AuthenticatedAtUtc is { } authenticatedAt)
        {
            session[AuthClaims.AuthenticationTime] = authenticatedAt.ToUnixTimeSeconds();
        }

        // TokenIssuer decided that a role of the user requires a second factor this chain did not sign in with: it
        // passed the user without permissions, and the token says why.
        if (secondFactorPending)
        {
            session[AuthClaims.SecondFactorRequired] = true;
        }

        var descriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Claims = session,
            Issuer = options.Issuer,
            Audience = options.Audience,
            IssuedAt = now,
            NotBefore = now,
            Expires = now.AddMinutes(options.AccessTokenMinutes),
            SigningCredentials = _signingCredentials,
        };

        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    public string CreateRefreshToken()
        => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));

    public string HashRefreshToken(string refreshToken)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(refreshToken)));
}
