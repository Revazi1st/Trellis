using Trellis.Application.Abstractions;
using Trellis.SharedKernel.Messaging;
using Trellis.SharedKernel.Results;

namespace Trellis.Application.Features.Outbox.RedriveOutboxMessage;

/// <summary>
/// The port tracks the re-drive and the UnitOfWork decorator commits it, with the request's idempotency
/// reservation; a re-drive that lost the race to another is that commit's <c>Concurrency.Conflict</c>.
/// "Now" is the application's clock, the one the processor compares a row's next attempt with.
/// </summary>
internal sealed class RedriveOutboxMessageCommandHandler(IOutboxOperations outbox, TimeProvider timeProvider)
    : ICommandHandler<RedriveOutboxMessageCommand>
{
    public async Task<Result> Handle(RedriveOutboxMessageCommand command, CancellationToken cancellationToken)
        => await outbox.RedriveAsync(command.MessageId, timeProvider.GetUtcNow(), cancellationToken)
            ? Result.Success()
            : Result.Failure(OutboxOperationErrors.DeadLetterNotFound(command.MessageId));
}
