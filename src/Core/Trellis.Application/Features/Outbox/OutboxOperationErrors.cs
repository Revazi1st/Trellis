using Trellis.SharedKernel.Results;

namespace Trellis.Application.Features.Outbox;

public static class OutboxOperationErrors
{
    /// <summary>
    /// One code for every reason the row is not there to re-drive: it never existed, it is pending or processed,
    /// it was already re-driven or swept, or it is another tenant's. A second code ("not dead-lettered") would
    /// tell a caller that an id exists. The id is not put in the sentence: the caller sent it.
    /// </summary>
    public static Error DeadLetterNotFound(Guid id) => Error.NotFound(
        "Outbox.DeadLetterNotFound",
        "No dead-lettered message has this id; it may already have been re-driven or removed.");
}
