namespace Trellis.Persistence.Identity.SecondFactor;

/// <summary>What <see cref="TotpVerifier"/> made of a code.</summary>
internal enum TotpOutcome
{
    /// <summary>The code of a step above the last accepted one, and this call's statement recorded that step.</summary>
    Accepted,

    /// <summary>Not the code of the current step or of a neighbour, or not six digits.</summary>
    Incorrect,

    /// <summary>The code of a step already accepted (by an earlier sign-in, or by a request racing this one).</summary>
    Replayed,

    /// <summary>
    /// No configured key opens the stored seed: nothing was checked. <c>CheckAsync</c>'s guard for a caller that skipped
    /// <c>Readable</c>; the service checks it first and answers <c>Auth.SecondFactorUnreadable</c> itself.
    /// </summary>
    Unreadable,
}
