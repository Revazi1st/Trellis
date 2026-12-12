namespace Trellis.Persistence.Identity.SecondFactor;

/// <summary>
/// An authenticator row as one request read it, with its seed opened. The envelope is kept as read because every
/// statement that accepts a step names it: a key replaced after this read matches no row (INT2).
/// </summary>
internal sealed class StoredAuthenticator
{
    public required Guid UserId { get; init; }

    public required string Envelope { get; init; }

    public required long LastAcceptedStep { get; init; }

    /// <summary>The seed; null when no configured key opens the envelope.</summary>
    public byte[]? Seed { get; init; }

    /// <summary>True when the first configured key opened it; false asks the accepting statement to write it back.</summary>
    public bool UnderCurrentKey { get; init; }

    public bool Readable => Seed is not null;
}
