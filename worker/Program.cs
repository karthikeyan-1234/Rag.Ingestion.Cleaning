using Rag.Ingestion.Worker;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddCleaningWorker(builder.Configuration);

var app = builder.Build();
app.MapHealthChecks("/health/live", new() { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new() { Predicate = check => check.Tags.Contains("ready") });
app.Run();
