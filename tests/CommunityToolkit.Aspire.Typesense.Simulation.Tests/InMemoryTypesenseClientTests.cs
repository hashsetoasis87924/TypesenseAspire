using Typesense;
using Xunit;

namespace CommunityToolkit.Aspire.Typesense.Simulation.Tests;

public record Song(string Id, string Title, string Artist, int Year, double Rating, string[] Tags);

public sealed class InMemoryTypesenseClientTests
{
    private static Schema SongSchema() => new(
        "songs",
        new[]
        {
            new Field("id", FieldType.String),
            new Field("title", FieldType.String),
            new Field("artist", FieldType.String, facet: true),
            new Field("year", FieldType.Int32, facet: true),
            new Field("rating", FieldType.Float, facet: true),
            new Field("tags", FieldType.StringArray, facet: true),
        },
        "year");

    private static readonly Song[] Seed =
    [
        new("1", "Bohemian Rhapsody", "Queen", 1975, 4.9, ["rock", "classic"]),
        new("2", "Stairway to Heaven", "Led Zeppelin", 1971, 4.8, ["rock", "classic"]),
        new("3", "Hotel California", "Eagles", 1976, 4.7, ["rock"]),
        new("4", "Imagine", "John Lennon", 1971, 4.5, ["pop"]),
        new("5", "Superstition", "Stevie Wonder", 1972, 4.4, ["funk", "pop"]),
    ];

    private static async Task<(InMemoryTypesenseClient Client, List<Song> Docs)> CreateSeededAsync()
    {
        var client = new InMemoryTypesenseClient();
        await client.CreateCollection(SongSchema());
        await client.ImportDocuments("songs", Seed);
        return (client, Seed.ToList());
    }

    [Fact]
    public async Task CreateCollection_ReturnsCollection_WithNumberOfDocuments()
    {
        var client = new InMemoryTypesenseClient();
        var response = await client.CreateCollection(SongSchema());
        Assert.Equal("songs", response.Name);
        Assert.Equal(0, response.NumberOfDocuments);
    }

    [Fact]
    public async Task CreateCollection_DuplicateName_Throws()
    {
        var client = new InMemoryTypesenseClient();
        await client.CreateCollection(SongSchema());
        await Assert.ThrowsAsync<TypesenseApiConflictException>(() => client.CreateCollection(SongSchema()));
    }

    [Fact]
    public async Task CreateDocument_ThenRetrieveDocument_RoundTrips()
    {
        var (client, _) = await CreateSeededAsync();
        var song = new Song("99", "Test Song", "Tester", 2020, 4.0, ["test"]);
        var created = await client.CreateDocument("songs", song);
        Assert.Equal("99", created.Id);

        var retrieved = await client.RetrieveDocument<Song>("songs", "99");
        Assert.Equal("Test Song", retrieved.Title);
    }

    [Fact]
    public async Task CreateDocument_DuplicateId_Throws()
    {
        var (client, _) = await CreateSeededAsync();
        await Assert.ThrowsAsync<TypesenseApiConflictException>(
            () => client.CreateDocument("songs", new Song("1", "Dup", "X", 2000, 1, [])));
    }

    [Fact]
    public async Task UpsertDocument_ExistingId_Replaces()
    {
        var (client, _) = await CreateSeededAsync();
        await client.UpsertDocument("songs", new Song("1", "Replaced", "Queen", 1975, 4.9, ["rock"]));
        var doc = await client.RetrieveDocument<Song>("songs", "1");
        Assert.Equal("Replaced", doc.Title);
    }

    [Fact]
    public async Task UpdateDocument_PatchesExistingDocument()
    {
        var (client, _) = await CreateSeededAsync();
        await client.UpdateDocument("songs", "1", new { rating = 5.0 });
        var doc = await client.RetrieveDocument<Song>("songs", "1");
        Assert.Equal(5.0, doc.Rating);
        Assert.Equal("Bohemian Rhapsody", doc.Title);
    }

    [Fact]
    public async Task DeleteDocument_RemovesDocument()
    {
        var (client, _) = await CreateSeededAsync();
        var deleted = await client.DeleteDocument<Song>("songs", "1");
        Assert.Equal("1", deleted.Id);
        await Assert.ThrowsAsync<TypesenseApiNotFoundException>(() => client.RetrieveDocument<Song>("songs", "1"));
    }

    [Fact]
    public async Task Search_MatchesSubstring_CaseInsensitive()
    {
        var (client, _) = await CreateSeededAsync();
        var result = await client.Search<Song>("songs", new SearchParameters("bohemian", "title"));
        Assert.Equal(1, result.Found);
        Assert.Equal("Bohemian Rhapsody", result.Hits.Single().Document.Title);
    }

    [Fact]
    public async Task Search_EmptyQuery_ReturnsAll()
    {
        var (client, _) = await CreateSeededAsync();
        var result = await client.Search<Song>("songs", new SearchParameters("", "title"));
        Assert.Equal(5, result.Found);
    }

    [Fact]
    public async Task Search_FilterByEquals()
    {
        var (client, _) = await CreateSeededAsync();
        var result = await client.Search<Song>("songs", new SearchParameters("", "title") { FilterBy = "artist:=Queen" });
        Assert.Equal(1, result.Found);
        Assert.Equal("Queen", result.Hits.Single().Document.Artist);
    }

    [Fact]
    public async Task Search_FilterByNumericComparison()
    {
        var (client, _) = await CreateSeededAsync();
        var result = await client.Search<Song>("songs", new SearchParameters("", "title") { FilterBy = "year:>=1975" });
        Assert.Equal(2, result.Found);
    }

    [Fact]
    public async Task Search_FilterByRange()
    {
        var (client, _) = await CreateSeededAsync();
        var result = await client.Search<Song>("songs", new SearchParameters("", "title") { FilterBy = "year:[1971..1972]" });
        Assert.Equal(3, result.Found);
    }

    [Fact]
    public async Task Search_FilterByValueList()
    {
        var (client, _) = await CreateSeededAsync();
        var result = await client.Search<Song>("songs", new SearchParameters("", "title") { FilterBy = "year:[1975, 1976]" });
        Assert.Equal(2, result.Found);
    }

    [Fact]
    public async Task Search_FilterByAndCombination()
    {
        var (client, _) = await CreateSeededAsync();
        var result = await client.Search<Song>("songs", new SearchParameters("", "title") { FilterBy = "artist:Queen && year:>1970" });
        Assert.Equal(1, result.Found);
    }

    [Fact]
    public async Task Search_FilterByOrCombination()
    {
        var (client, _) = await CreateSeededAsync();
        var result = await client.Search<Song>("songs", new SearchParameters("", "title") { FilterBy = "artist:Queen || artist:Eagles" });
        Assert.Equal(2, result.Found);
    }

    [Fact]
    public async Task Search_FilterMatchesArrayField()
    {
        var (client, _) = await CreateSeededAsync();
        var result = await client.Search<Song>("songs", new SearchParameters("", "title") { FilterBy = "tags:classic" });
        Assert.Equal(2, result.Found);
    }

    [Fact]
    public async Task Search_SortByNumericDescending()
    {
        var (client, _) = await CreateSeededAsync();
        var result = await client.Search<Song>("songs", new SearchParameters("", "title") { SortBy = "year:desc" });
        Assert.Equal(1976, result.Hits[0].Document.Year);
        Assert.Equal(1971, result.Hits[^1].Document.Year);
    }

    [Fact]
    public async Task Search_Pagination_Works()
    {
        var (client, _) = await CreateSeededAsync();
        var page1 = await client.Search<Song>("songs", new SearchParameters("", "title") { Page = 1, PerPage = 2 });
        var page2 = await client.Search<Song>("songs", new SearchParameters("", "title") { Page = 2, PerPage = 2 });
        Assert.Equal(2, page1.Hits.Count);
        Assert.Equal(2, page2.Hits.Count);
        Assert.Equal(5, page1.Found);
        Assert.NotEqual(page1.Hits[0].Document.Id, page2.Hits[0].Document.Id);
    }

    [Fact]
    public async Task Search_Facets_CountValues()
    {
        var (client, _) = await CreateSeededAsync();
        var result = await client.Search<Song>("songs", new SearchParameters("", "title") { FacetBy = "artist" });
        var artistFacet = Assert.Single(result.FacetCounts);
        Assert.Equal("artist", artistFacet.FieldName);
        Assert.All(artistFacet.Counts, c => Assert.True(c.Count > 0));
    }

    [Fact]
    public async Task DeleteDocuments_ByFilter_RemovesMatching()
    {
        var (client, _) = await CreateSeededAsync();
        var response = await client.DeleteDocuments("songs", "tags:rock", 100);
        Assert.Equal(3, response.NumberOfDeleted);
    }

    [Fact]
    public async Task TruncateCollection_RemovesAllDocuments()
    {
        var (client, _) = await CreateSeededAsync();
        var response = await client.TruncateCollection("songs");
        Assert.Equal(5, response.NumDeleted);
        var result = await client.Search<Song>("songs", new SearchParameters("", "title"));
        Assert.Equal(0, result.Found);
    }

    [Fact]
    public async Task ImportDocuments_ReportsFailuresPerDocument()
    {
        var client = new InMemoryTypesenseClient();
        await client.CreateCollection(SongSchema());
        var responses = await client.ImportDocuments(
            "songs",
            new List<Song>
            {
                new("1", "A", "B", 2000, 1, []),
                new("1", "Duplicate", "C", 2001, 2, []),
                new("2", "OK", "D", 2002, 3, []),
            },
            importType: ImportType.Create);
        Assert.Equal(3, responses.Count);
        Assert.True(responses[0].Success);
        Assert.False(responses[1].Success);
        Assert.True(responses[2].Success);
    }

    [Fact]
    public async Task MultiSearch_ReturnsPerQueryResults()
    {
        var (client, _) = await CreateSeededAsync();
        var result = await client.MultiSearch<Song>(new MultiSearchParameters("songs", "imagine", "title"));
        Assert.Equal(1, result.Found);
        Assert.Equal("Imagine", result.Hits.Single().Document.Title);
    }

    [Fact]
    public async Task RetrieveHealth_ReturnsOk()
    {
        var client = new InMemoryTypesenseClient();
        Assert.True((await client.RetrieveHealth()).Ok);
    }

    [Fact]
    public async Task Keys_CreateListDelete_RoundTrip()
    {
        var client = new InMemoryTypesenseClient();
        var created = await client.CreateKey(new Key("search key", ["documents:search"], ["songs"]));
        var retrieved = await client.RetrieveKey(created.Id);
        Assert.Equal("search key", retrieved.Description);
        var deleted = await client.DeleteKey(created.Id);
        Assert.Equal(created.Id, deleted.Id);
    }

    [Fact]
    public async Task Aliases_UpsertRetrieveDelete()
    {
        var client = new InMemoryTypesenseClient();
        await client.CreateCollection(SongSchema());
        await client.ImportDocuments("songs", new[] { Seed[3] });
        await client.UpsertCollectionAlias("music", new CollectionAlias("songs"));
        var alias = await client.RetrieveCollectionAlias("music");
        Assert.Equal("songs", alias.CollectionName);
        // Search through the alias resolves to the underlying collection.
        var result = await client.Search<Song>("music", new SearchParameters("imagine", "title"));
        Assert.Equal(1, result.Found);
        await client.DeleteCollectionAlias("music");
    }

    [Fact]
    public void GenerateScopedSearchKey_ProducesDigestPlusPayload()
    {
        var client = new InMemoryTypesenseClient();
        var parameters = "{\"filter_by\":\"user_id:1\"}";
        var key = client.GenerateScopedSearchKey("secret", parameters);
        // The key is a 32-byte hex digest (64 chars) followed by the base64-encoded parameters.
        var payload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(parameters));
        Assert.EndsWith(payload, key, StringComparison.Ordinal);
        Assert.Equal(64, key.Length - payload.Length);
    }

    [Fact]
    public async Task Search_MissingCollection_Throws()
    {
        var client = new InMemoryTypesenseClient();
        await Assert.ThrowsAsync<TypesenseApiNotFoundException>(
            () => client.Search<Song>("nope", new SearchParameters("x", "title")));
    }
}
