using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Trellis.Application.Abstractions;
using Trellis.Application.Authorization;

namespace Trellis.Api.Common.Http;

/// <summary>ICurrentUser adapter over the ambient HttpContext; anonymous requests yield nulls.</summary>
internal sealed class CurrentUser(IHttpContextAccessor httpContextAccessor) : ICurrentUser
{
    /// <summary>
    /// The name the bearer handler's inbound claim map gives <c>amr</c> (<c>MapInboundClaims</c> is left on, so <c>sub</c>
    /// and <c>email</c> arrive as every project expects); the map has no name for <c>auth_time</c>, which is also read as
    /// <see cref="ClaimTypes.AuthenticationInstant"/> in case a project adds one.
    /// </summary>
    private const string MappedAuthenticationMethods = "http://schemas.microsoft.com/claims/authnmethodsreferences";

    /// <summary>The latest instant a <see cref="DateTimeOffset"/> holds, in seconds: a larger <c>auth_time</c> is no instant.</summary>
    private static readonly long LatestInstantSeconds = DateTimeOffset.MaxValue.ToUnixTimeSeconds();

    private readonly Lazy<CurrentSession?> _session = new(() => SessionOf(httpContextAccessor.HttpContext?.User));

    private ClaimsPrincipal? Principal => httpContextAccessor.HttpContext?.User;

    public Guid? UserId
        => Guid.TryParse(Principal?.FindFirstValue(ClaimTypes.NameIdentifier), out Guid id) ? id : null;

    public string? UserName => Principal?.FindFirstValue(ClaimTypes.Name);

    /// <summary>Parsed once per request (this adapter is scoped), on first use: after authentication has run.</summary>
    public CurrentSession? Session => _session.Value;

    /// <summary>
    /// The epoch from <c>session_epoch</c> (an integer; without one the token says nothing of its session, and the whole
    /// value is null), the instant from <c>auth_time</c> in seconds (null when absent or unreadable: not recent), and the
    /// methods from every <c>amr</c> claim under either name (a name this code does not know is ignored).
    /// </summary>
    private static CurrentSession? SessionOf(ClaimsPrincipal? principal)
    {
        if (principal is null
            || !int.TryParse(principal.FindFirstValue(AuthClaims.SessionEpoch), NumberStyles.None, CultureInfo.InvariantCulture, out int epoch))
        {
            return null;
        }

        string? authenticationTime = principal.FindFirstValue(AuthClaims.AuthenticationTime)
                                     ?? principal.FindFirstValue(ClaimTypes.AuthenticationInstant);
        DateTimeOffset? authenticatedAt =
            long.TryParse(authenticationTime, NumberStyles.None, CultureInfo.InvariantCulture, out long seconds) && seconds <= LatestInstantSeconds
                ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                : null;

        AuthenticationMethods methods = AuthClaims.Parse(principal.Claims
            .Where(static claim => claim.Type is AuthClaims.AuthenticationMethods or MappedAuthenticationMethods)
            .Select(static claim => claim.Value));

        return new CurrentSession(epoch, authenticatedAt, methods);
    }
}
