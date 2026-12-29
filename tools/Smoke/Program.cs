// Puts one synthetic document on the input queue. Needs RAG_PG (connection string) and RAG_MESSAGE_KEY.
using Rag.Ingestion.Cleaning;
using Rag.Ingestion.Worker;
using Rebus.Activation;
using Rebus.Config;
using Rebus.Encryption;
using Rebus.Serialization.Json;

string Required(string name) =>
    Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"Set {name} first.");

using var activator = new BuiltinHandlerActivator();
var bus = Configure.With(activator)
    .Transport(t => t.UsePostgreSqlAsOneWayClient(Required("RAG_PG"), "rag_messages"))
    .Serialization(s => s.UseSystemTextJson())
    .Options(o => o.EnableEncryption(Required("RAG_MESSAGE_KEY")))
    .Start();

var id = $"smoke-{DateTime.UtcNow:yyyyMMddHHmmss}";
await bus.Advanced.Routing.Send("rag-clean", new CleanDocument(new ExtractedFilePackage(
    id, "v1", "t1", "smoke.txt", "txt",
    "Claim for Fatima Noor. Call +971 50 123 4567, mail fatima@example.com, card 4111 1111 1111 1111.",
    null, 0.99, 1)));
Console.WriteLine($"Sent {id}");
