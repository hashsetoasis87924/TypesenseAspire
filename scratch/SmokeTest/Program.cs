using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Typesense;
using CommunityToolkit.Aspire.Typesense.Client;
using CommunityToolkit.Aspire.Typesense.Simulation;

var builder = Host.CreateApplicationBuilder(args);

// "Existing .NET app" style usage: one line, zero infrastructure.
builder.AddTypesenseClient("typesense", options =>
    options.UseSimulation(sim =>
        sim.WithCollection("books", new[]
        {
            new Book("1", "The Pragmatic Programmer", "Andrew Hunt", 1999),
            new Book("2", "Clean Code", "Robert Martin", 2008),
            new Book("3", "The Mythical Man-Month", "Frederick Brooks", 1975),
        })));

using var host = builder.Build();
var client = host.Services.GetRequiredService<ITypesenseClient>();

var results = await client.Search<Book>("books", new Typesense.SearchParameters("code", "title") { FilterBy = "year:>=1990" });
Console.WriteLine($"Search 'code' (year>=1990): {results.Found} hit(s)");
foreach (var hit in results.Hits)
{
    Console.WriteLine($"  - {hit.Document.Title} ({hit.Document.Year})");
}

record Book(string Id, string Title, string Author, int Year);
