using Microsoft.Extensions.Options;
using Rag.Ingestion.Cleaning;
using Rebus.Bus;
using Rebus.Extensions;
using Rebus.Handlers;
using Rebus.Messages;
using Rebus.Pipeline;

namespace Rag.Ingestion.Worker;

/// <summary>Routes each outcome. Crashes are left to Rebus, which retries and then moves the message to the error queue.</summary>
public sealed class CleanDocumentHandler(
    ICleanupManager cleanup, IBus bus, IMessageContext context, IOptions<WorkerOptions> options)
    : IHandleMessages<CleanDocument>
{
    public async Task Handle(CleanDocument message)
    {
        var package = message.Package;
        var outcome = await cleanup.CleanFileAsync(package, context.GetCancellationToken());

        if (outcome.Handling == OutcomeHandling.ReadyForIndexing)
        {
            await bus.Send(new DocumentCleaned(RagHandoff.Create(outcome, package)));
            return;
        }

        if (outcome.Handling == OutcomeHandling.DeferredForRetry)
        {
            var deferrals = context.Headers.TryGetValue(Headers.DeferCount, out var value) ? int.Parse(value) : 0;
            var delays = options.Value.RetryDelays;
            if (deferrals < delays.Length)
            {
                // Forwards the original (still encrypted) message with a later visibility time.
                await bus.Advanced.TransportMessage.Defer(delays[deferrals]);
                return;
            }
        }

        await bus.Send(new DocumentHeld(package.TenantId, package.FileId, package.VersionTag, outcome.Handling,
            outcome.ContentSha256, outcome.NotesAndWarnings));
    }
}
