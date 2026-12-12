using Microsoft.Extensions.Options;

namespace Trellis.Persistence.Identity.SecondFactor;

/// <summary>
/// What <c>IdentityService</c> takes for the second factor, in one parameter: the verifier, the recovery codes, the
/// protector that writes a new key's envelope, the options (read when a member needs them, never when constructed) and
/// the clock. Registered by <c>AddPersistence</c> beside the service, so every host that constructs one constructs both.
/// </summary>
internal sealed class SecondFactorCollaborators(
    TotpVerifier verifier,
    RecoveryCodeStore recoveryCodes,
    SecondFactorProtector protector,
    IOptions<SecondFactorOptions> options,
    TimeProvider timeProvider)
{
    public TotpVerifier Verifier { get; } = verifier;

    public RecoveryCodeStore RecoveryCodes { get; } = recoveryCodes;

    public SecondFactorProtector Protector { get; } = protector;

    public IOptions<SecondFactorOptions> Options { get; } = options;

    public TimeProvider Clock { get; } = timeProvider;
}
