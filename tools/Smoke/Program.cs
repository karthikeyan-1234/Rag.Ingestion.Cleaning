// Test tool: sends synthetic documents to the input queue and prints what comes out.
// Needs RAG_PG (connection string) and RAG_MESSAGE_KEY.
//   dotnet run --project tools/Smoke                  send the sample claim
//   dotnet run --project tools/Smoke -- list          list the scenarios
//   dotnet run --project tools/Smoke -- send <name>   send one scenario, or "all"
//   dotnet run --project tools/Smoke -- read          print and REMOVE results from rag-index and rag-review
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rag.Ingestion.Cleaning;
using Rag.Ingestion.Worker;
using Rebus.Activation;
using Rebus.Config;
using Rebus.Encryption;
using Rebus.Logging;
using Rebus.Serialization.Json;

// All values are invented. Card and IBAN numbers are published test values.
var scenarios = new Dictionary<string, (string Text, double? Ocr, string Tenant)>
{
    ["claim"] = ("Claim for Fatima Noor. Call +971 50 123 4567, mail fatima@example.com, card 4111 1111 1111 1111.", 0.99, "t1"),
    ["same-person"] = ("Follow-up: Fatima Noor phoned again from 050 123 4567.", 0.99, "t1"),
    ["no-pii"] = ("The warehouse roof inspection is due every six months. Gutters must be cleared before the rains.", 0.99, "t1"),
    ["iban-and-id"] = ("Refund to IBAN AE07 0331 2345 6789 0123 456. Emirates ID 784-1987-1234567-1.", 0.99, "t1"),
    ["secret"] = ("Deployment notes: set password = Sup3r!Secret#2026 before the first run.", 0.99, "t1"),
    ["hidden-characters"] = ("Contact: fati\u200Bma@exam\u00ADple.com for the pol\u200Bicy.", 0.99, "t1"),
    ["low-ocr"] = ("Invoice total 4,200 AED for roof repair.", 0.31, "t1"),
    ["garbled"] = ("Invoice \uFFFD\uFFFD\uFFFD\uFFFD\uFFFD\uFFFD total \uE000\uE001\uE002\uE003 due", 0.99, "t1"),
    ["empty"] = ("   \n\n   ", 0.99, "t1"),
    ["clauses"] = ("1.1 Cover applies to water damage reported within thirty days.\n1.2 The excess is payable before settlement.\n1.3 Claims for wear and tear are not covered.\n1.4 Disputes are reviewed by the claims committee.", 0.99, "t1"),
    ["unknown-tenant"] = ("Claim for Fatima Noor.", 0.99, "no-such-tenant"),
};

var command = args.Length > 0 ? args[0] : "send";
if (command == "list")
{
    Console.WriteLine(string.Join(Environment.NewLine, scenarios.Keys));
    return 0;
}

string Required(string name) =>
    Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"Set {name} first.");
var connection = Required("RAG_PG");
var key = Required("RAG_MESSAGE_KEY");

if (command == "read")
{
    var json = new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };
    var count = 0;
    var gate = new object();
    void Print(string queue, object message)
    {
        lock (gate)
        {
            count++;
            Console.WriteLine($"--- {queue}");
            Console.WriteLine(JsonSerializer.Serialize(message, message.GetType(), json));
        }
    }

    BuiltinHandlerActivator Listen(string queue)
    {
        var activator = new BuiltinHandlerActivator();
        activator.Handle<DocumentCleaned>(m => { Print(queue, m); return Task.CompletedTask; });
        activator.Handle<DocumentHeld>(m => { Print(queue, m); return Task.CompletedTask; });
        Configure.With(activator)
            .Logging(l => l.None())
            .Transport(t => t.UsePostgreSql(connection, "rag_messages", queue))
            .Serialization(s => s.UseSystemTextJson())
            .Options(o => o.EnableEncryption(key))
            .Start();
        return activator;
    }

    using var index = Listen("rag-index");
    using var review = Listen("rag-review");
    await Task.Delay(TimeSpan.FromSeconds(8));
    Console.WriteLine($"{count} message(s) read");
    return 0;
}

var name = args.Length > 1 ? args[1] : "claim";
if (command != "send" || (name != "all" && !scenarios.ContainsKey(name)))
{
    Console.Error.WriteLine("Usage: list | send <scenario|all> | read");
    return 1;
}

using var sender = new BuiltinHandlerActivator();
var bus = Configure.With(sender)
    .Logging(l => l.None())
    .Transport(t => t.UsePostgreSqlAsOneWayClient(connection, "rag_messages"))
    .Serialization(s => s.UseSystemTextJson())
    .Options(o => o.EnableEncryption(key))
    .Start();

foreach (var scenario in name == "all" ? scenarios.Keys.ToArray() : [name])
{
    var (text, ocr, tenant) = scenarios[scenario];
    var id = $"{scenario}-{DateTime.UtcNow:HHmmss}";
    await bus.Advanced.Routing.Send("rag-clean", new CleanDocument(new ExtractedFilePackage(
        id, "v1", tenant, $"{scenario}.txt", "txt", text, null, ocr, 1)));
    Console.WriteLine($"Sent {id}");
}

return 0;
