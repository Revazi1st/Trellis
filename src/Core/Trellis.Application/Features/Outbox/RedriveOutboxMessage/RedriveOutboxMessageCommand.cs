using Trellis.SharedKernel.Messaging;

namespace Trellis.Application.Features.Outbox.RedriveOutboxMessage;

/// <summary>Gives the dead letter <paramref name="MessageId"/> a fresh retry budget; the handlers already credited for it stay credited.</summary>
public sealed record RedriveOutboxMessageCommand(Guid MessageId) : ICommand;
