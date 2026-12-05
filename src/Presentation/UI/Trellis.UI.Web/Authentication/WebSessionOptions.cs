using System.ComponentModel.DataAnnotations;

namespace Trellis.UI.Web.Authentication;

/// <summary>
/// The web session's limits (section <c>Session</c>), validated at boot. The browser holds one cookie
/// that names a session kept in this host's memory with the API's token pair (ADR-0007's amendment on
/// the web session); nothing here is a secret.
/// </summary>
internal sealed class WebSessionOptions : IValidatableObject
{
    public const string SectionName = "Session";

    /// <summary>
    /// The cookie's name. A deployment served over HTTPS under one host name may choose a name that starts
    /// with <c>__Host-</c>: outside development the cookie is always Secure, host-only and on the path
    /// <c>/</c>, which is what that prefix makes a browser insist on.
    /// </summary>
    [Required(ErrorMessage = "Session:CookieName is required.")]
    [RegularExpression("^[A-Za-z0-9_.-]{1,64}$", MatchTimeoutInMilliseconds = 1000,
        ErrorMessage = "Session:CookieName takes 1 to 64 letters, digits, '_', '.' or '-'.")]
    public string CookieName { get; init; } = "web-session";

    /// <summary>A session nobody used for this long ends. Longer than the API's <c>RefreshTokenDays</c> has no effect: the refresh token ends first.</summary>
    [Range(1, 8760, ErrorMessage = "Session:IdleTimeoutHours must be between {1} and {2}.")]
    public int IdleTimeoutHours { get; init; } = 168;

    /// <summary>A session ends this long after it started, however much it was used.</summary>
    [Range(1, 365, ErrorMessage = "Session:AbsoluteLifetimeDays must be between {1} and {2}.")]
    public int AbsoluteLifetimeDays { get; init; } = 30;

    /// <summary>
    /// How many sessions one user may hold on this host at a time. Starting one more ends that user's
    /// least recently used session: a bound on what the host keeps in memory per account. A user is the
    /// access token's <c>sub</c> claim; tokens without one are counted together, so the limit is then for
    /// the whole host.
    /// </summary>
    [Range(1, 100, ErrorMessage = "Session:MaxSessionsPerUser must be between {1} and {2}.")]
    public int MaxSessionsPerUser { get; init; } = 10;

    /// <summary>
    /// The origins a browser calls this host by, each as <c>https://host[:port]</c>, when the proxy in
    /// front does not pass the browser's <c>Host</c> header on. Empty when it does: every request then
    /// names its own origin.
    /// </summary>
    public IReadOnlyList<string> PublicOrigins { get; init; } = [];

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (IdleTimeoutHours > AbsoluteLifetimeDays * 24)
        {
            yield return new ValidationResult(
                $"{SectionName}:{nameof(IdleTimeoutHours)} cannot be longer than {SectionName}:{nameof(AbsoluteLifetimeDays)}.",
                [nameof(IdleTimeoutHours)]);
        }

        if (PublicOrigins.Any(static origin => !SameOrigin.IsAnOrigin(origin)))
        {
            yield return new ValidationResult(
                $"{SectionName}:{nameof(PublicOrigins)} takes origins such as https://app.example.com: a scheme, a host and an optional port, with nothing after.",
                [nameof(PublicOrigins)]);
        }
    }
}
