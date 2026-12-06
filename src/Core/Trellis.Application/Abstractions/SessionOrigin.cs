namespace Trellis.Application.Abstractions;

/// <summary>
/// How a chain of refresh tokens was signed in: the flags RFC 8176's <c>amr</c> values name. A chain's methods are
/// never <see cref="None"/>: every chain begins with a verified credential.
/// </summary>
[Flags]
public enum AuthenticationMethods
{
    /// <summary>No method: never the methods of a chain.</summary>
    None = 0,

    /// <summary>A password (<c>pwd</c>).</summary>
    Password = 1,

    /// <summary>A one-time code (<c>otp</c>).</summary>
    OneTimePassword = 2,

    /// <summary>Proof of possession of a software-secured key (<c>swk</c>).</summary>
    SoftwareKey = 4,

    /// <summary>Two factors stood behind the sign-in (<c>mfa</c>).</summary>
    MultipleFactors = 8,
}

/// <summary>
/// Where a chain of refresh tokens began, minted once when a credential is verified and inherited, unchanged, by every
/// token a rotation hands on: the account's session epoch at that sign-in, when it happened, and how. A chain is alive
/// only while its epoch is the account's; a cut-off (a sign-out everywhere, a password change, a detected replay) moves
/// the account's epoch, which ends every chain that began before it, a successor saved after it included. The instant is
/// kept for recency alone and is never compared with a cut-off; it is null for a chain that began before the instant
/// was recorded.
/// </summary>
public sealed record SessionOrigin(int Epoch, DateTimeOffset? AuthenticatedAtUtc, AuthenticationMethods Methods);

/// <summary>
/// A refresh token a rotation consumed: its user, and the origin the token was stored with, read from the token's own
/// row and never from the account, which is the origin the successor must carry.
/// </summary>
public sealed record ConsumedRefreshToken(Guid UserId, SessionOrigin Origin);

/// <summary>
/// What a cut-off answered: the account's epoch after it moved, which a pair issued by the same request carries, and
/// how many refresh tokens it marked revoked (the tokens of an earlier epoch that carried no marker yet).
/// </summary>
public sealed record SessionCutOff(int Epoch, int RevokedCount);

/// <summary>
/// A user whose credential was verified in this request: the user, the account's session epoch read in the same row
/// read as the credential (or the epoch the request's own cut-off answered), and the methods verified. A pair issued for
/// it begins a new chain at that epoch, at the handler's clock.
/// </summary>
public sealed record VerifiedUser(AuthenticatedUser User, int SessionEpoch, AuthenticationMethods Methods);

/// <summary>
/// What step-up needs of the account: its session epoch, and whether it has a second factor (a session must then have
/// signed in with two to count as recent).
/// </summary>
public sealed record SessionFacts(int SessionEpoch, bool HasSecondFactor);

/// <summary>
/// What the caller's access token says of its sign-in: the epoch its chain began under, when, and how. A refresh does
/// not renew it: the instant and the methods are the chain's own.
/// </summary>
public sealed record CurrentSession(int Epoch, DateTimeOffset? AuthenticatedAtUtc, AuthenticationMethods Methods);
