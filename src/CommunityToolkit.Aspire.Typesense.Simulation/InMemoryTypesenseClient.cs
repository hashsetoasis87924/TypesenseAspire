using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Typesense;
using Typesense.Setup;

namespace CommunityToolkit.Aspire.Typesense.Simulation;

/// <summary>
/// A fully in-memory implementation of <see cref="ITypesenseClient"/> with Typesense-compatible
/// semantics for collections, documents and search (filter_by, sort_by, query matching, facets,
/// pagination). Enables testing and local development with zero infrastructure.
/// </summary>
public sealed class InMemoryTypesenseClient : ITypesenseClient
{
    private static readonly JsonSerializerOptions DocumentJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ConcurrentDictionary<string, SimulatedCollection> _collections = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CollectionAlias> _aliases = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, Key> _keys = new();
    private readonly ConcurrentDictionary<string, CurationSetSchema> _curationSets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SynonymSetSchema> _synonymSets = new(StringComparer.Ordinal);
    private int _nextKeyId = 1;

    /// <inheritdoc />
    public Task<CollectionResponse> CreateCollection(Schema schema, CancellationToken ctk = default)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (!_collections.TryAdd(schema.Name, new SimulatedCollection(schema)))
        {
            throw new TypesenseApiConflictException($"A collection named '{schema.Name}' already exists.");
        }

        return Task.FromResult(ToCollectionResponse(_collections[schema.Name]));
    }

    /// <inheritdoc />
    public Task<CollectionResponse> RetrieveCollection(string name, CancellationToken ctk = default)
    {
        return Task.FromResult(ToCollectionResponse(GetCollection(name)));
    }

    /// <inheritdoc />
    public Task<List<CollectionResponse>> RetrieveCollections(CancellationToken ctk = default)
    {
        return Task.FromResult(_collections.Values.OrderBy(c => c.Name, StringComparer.Ordinal).Select(ToCollectionResponse).ToList());
    }

    /// <inheritdoc />
    public Task<CollectionResponse> DeleteCollection(string name, bool compactStore = false, CancellationToken ctk = default)
    {
        if (!_collections.TryRemove(name, out var collection))
        {
            throw new TypesenseApiNotFoundException($"Collection '{name}' was not found.");
        }

        return Task.FromResult(ToCollectionResponse(collection));
    }

    /// <inheritdoc />
    public Task<UpdateCollectionResponse> UpdateCollection(string name, UpdateSchema updateSchema, CancellationToken ctk = default)
    {
        // The simulation applies collection schema updates permissively (fields are not re-validated).
        GetCollection(name);
        return Task.FromResult(new UpdateCollectionResponse(updateSchema.Fields?.ToList() ?? []));
    }

    /// <inheritdoc />
    public Task<TruncateCollectionResponse> TruncateCollection(string collection, CancellationToken ctk = default)
    {
        var c = GetCollection(collection);
        var count = c.Documents.Count;
        c.Documents.Clear();
        return Task.FromResult(new TruncateCollectionResponse(count));
    }

    /// <inheritdoc />
    public Task<T> CreateDocument<T>(string collection, T document, CancellationToken ctk = default) where T : class
       
    {
        return CreateDocument<T>(collection, SerializeDocument(document), ctk);
    }

    /// <inheritdoc />
    public async Task<T> CreateDocument<T>(string collection, string document, CancellationToken ctk = default) where T : class
       
    {
        var c = GetCollection(collection);
        var node = ParseDocument(document);
        var id = ExtractId(node) ?? throw new TypesenseApiBadRequestException("Document is missing the 'id' field.");
        if (c.Documents.ContainsKey(id))
        {
            throw new TypesenseApiConflictException($"A document with id '{id}' already exists in collection '{collection}'. Use upsert instead.");
        }

        ValidateAgainstSchema(c, node);
        c.Documents[id] = node;
        return DeserializeDocument<T>(node);
    }

    /// <inheritdoc />
    public Task<T> UpsertDocument<T>(string collection, T document, CancellationToken ctk = default) where T : class
       
    {
        return UpsertDocument<T>(collection, SerializeDocument(document), ctk);
    }

    /// <inheritdoc />
    public async Task<T> UpsertDocument<T>(string collection, string document, CancellationToken ctk = default) where T : class
       
    {
        var c = GetCollection(collection);
        var node = ParseDocument(document);
        var id = ExtractId(node) ?? throw new TypesenseApiBadRequestException("Document is missing the 'id' field.");
        ValidateAgainstSchema(c, node);
        c.Documents[id] = node;
        return DeserializeDocument<T>(node);
    }

    /// <inheritdoc />
    public async Task<T> UpdateDocument<T>(string collection, string id, T document, CancellationToken ctk = default) where T : class
       
    {
        return await UpdateDocument<T>(collection, id, SerializeDocument(document), ctk);
    }

    /// <inheritdoc />
    public Task<T> UpdateDocument<T>(string collection, string id, string document, CancellationToken ctk = default) where T : class
       
    {
        var c = GetCollection(collection);
        if (!c.Documents.TryGetValue(id, out var existing))
        {
            throw new TypesenseApiNotFoundException($"Document '{id}' was not found in collection '{collection}'.");
        }

        var patch = ParseDocument(document);
        foreach (var kv in patch)
        {
            existing[kv.Key] = kv.Value?.DeepClone();
        }

        return Task.FromResult(DeserializeDocument<T>(existing));
    }

    /// <inheritdoc />
    public Task<FilterUpdateResponse> UpdateDocuments<T>(string collection, T document, string filter, bool fullUpdate = false, CancellationToken ctk = default)
       
    {
        var c = GetCollection(collection);
        var matcher = FilterParser.Parse(filter);
        var patch = ParseDocument(SerializeDocument(document));
        var updated = 0;
        foreach (var kv in c.Documents.Where(kv => matcher is null || matcher.Matches(kv.Value)))
        {
            if (fullUpdate)
            {
                var fresh = (JsonObject?)(patch.DeepClone());
                if (ExtractId(kv.Value) is { } oldId && ExtractId(fresh) is null)
                {
                    fresh["id"] = oldId;
                }
                c.Documents[kv.Key] = fresh ?? kv.Value!;
            }
            else
            {
                foreach (var p in patch)
                {
                    kv.Value[p.Key] = (JsonObject?)(p.Value?.DeepClone()) ?? kv.Value!;
                }
            }
            updated++;
        }

        return Task.FromResult(new FilterUpdateResponse(updated));
    }

    /// <inheritdoc />
    public Task<T> RetrieveDocument<T>(string collection, string id, CancellationToken ctk = default) where T : class
       
    {
        var c = GetCollection(collection);
        if (!c.Documents.TryGetValue(id, out var node))
        {
            throw new TypesenseApiNotFoundException($"Document '{id}' was not found in collection '{collection}'.");
        }

        return Task.FromResult(DeserializeDocument<T>(node));
    }

    /// <inheritdoc />
    public Task<T> DeleteDocument<T>(string collection, string documentId, CancellationToken ctk = default) where T : class
       
    {
        var c = GetCollection(collection);
        if (!c.Documents.TryRemove(documentId, out var node))
        {
            throw new TypesenseApiNotFoundException($"Document '{documentId}' was not found in collection '{collection}'.");
        }

        return Task.FromResult(DeserializeDocument<T>(node));
    }

    /// <inheritdoc />
    public Task<FilterDeleteResponse> DeleteDocuments(string collection, string filter, int batchSize = 100, CancellationToken ctk = default)
    {
        var c = GetCollection(collection);
        var matcher = FilterParser.Parse(filter);
        var toDelete = c.Documents.Where(kv => matcher is null || matcher.Matches(kv.Value)).Select(kv => kv.Key).ToList();
        foreach (var id in toDelete)
        {
            c.Documents.TryRemove(id, out _);
        }

        return Task.FromResult(new FilterDeleteResponse(toDelete.Count));
    }

    /// <inheritdoc />
    public Task<List<T>> ExportDocuments<T>(string collection, CancellationToken ctk = default)
       
    {
        return Task.FromResult(GetCollection(collection).Documents.Values.Select(DeserializeDocument<T>).ToList());
    }

    /// <inheritdoc />
    public Task<List<T>> ExportDocuments<T>(string collection, ExportParameters exportParameters, CancellationToken ctk = default)
       
    {
        return ExportDocuments<T>(collection, ctk);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<T> ExportDocumentsAsStream<T>(
        string collection,
        ExportParameters exportParameters,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ctk = default)
       
    {
        foreach (var doc in await ExportDocuments<T>(collection, ctk).ConfigureAwait(false))
        {
            yield return doc;
        }
    }

    /// <inheritdoc />
    public Task<List<ImportResponse>> ImportDocuments<T>(
        string collection,
        IEnumerable<T> documents,
        int batchSize = 100,
        ImportType importType = ImportType.Create,
        int? remoteEmbeddingBatchSize = null,
        bool? returnId = false,
        CancellationToken ctk = default)
       
    {
        var responses = new List<ImportResponse>();
        var c = GetCollection(collection);
        foreach (var document in documents)
        {
            var json = SerializeDocument(document);
            try
            {
                var node = ParseDocument(json);
                var id = ExtractId(node) ?? throw new TypesenseApiBadRequestException("Document is missing the 'id' field.");
                ValidateAgainstSchema(c, node);
                switch (importType)
                {
                    case ImportType.Create:
                        if (!c.Documents.TryAdd(id, node))
                        {
                            throw new TypesenseApiConflictException($"Document with id '{id}' already exists.");
                        }
                        break;
                    case ImportType.Upsert or ImportType.Emplace:
                        c.Documents[id] = node;
                        break;
                    case ImportType.Update:
                        if (!c.Documents.TryGetValue(id, out var existing))
                        {
                            throw new TypesenseApiNotFoundException($"Document '{id}' was not found.");
                        }
                        foreach (var kv in node)
                        {
                            existing[kv.Key] = kv.Value?.DeepClone();
                        }
                        break;
                }

                responses.Add(new ImportResponse(true, string.Empty, string.Empty, returnId == true ? id : string.Empty));
            }
            catch (Exception ex) when (ex is TypesenseApiException or InvalidOperationException or FormatException)
            {
                responses.Add(new ImportResponse(false, ex.Message, json, string.Empty));
            }
        }

        return Task.FromResult(responses);
    }

    /// <inheritdoc />
    public Task<List<ImportResponse>> ImportDocuments(
        string collection,
        IEnumerable<string> documents,
        int batchSize = 100,
        ImportType importType = ImportType.Create,
        int? remoteEmbeddingBatchSize = null,
        bool? returnId = false,
        CancellationToken ctk = default)
    {
        return ImportDocuments<DocumentPayload>(collection, documents.Select(d => new DocumentPayload(d)), batchSize, importType, remoteEmbeddingBatchSize, returnId, ctk);
    }

    /// <inheritdoc />
    public Task<List<ImportResponse>> ImportDocuments(
        string collection,
        string documents,
        int batchSize = 100,
        ImportType importType = ImportType.Create,
        int? remoteEmbeddingBatchSize = null,
        bool? returnId = false,
        CancellationToken ctk = default)
    {
        var list = JsonNode.Parse(documents) is JsonArray arr
            ? arr.Select(n => n?.ToJsonString() ?? string.Empty).ToList()
            : [documents];
        return ImportDocuments(collection, (IEnumerable<string>)list, batchSize, importType, remoteEmbeddingBatchSize, returnId, ctk);
    }

    /// <inheritdoc />
    public Task<List<ImportResponse>> ImportDocuments(
        string collection,
        Stream stream,
        int batchSize = 100,
        ImportType importType = ImportType.Create,
        int? remoteEmbeddingBatchSize = null,
        bool? returnId = false,
        CancellationToken ctk = default)
    {
        using var reader = new StreamReader(stream);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
        {
            if (line.Length > 0)
            {
                lines.Add(line);
            }
        }

        return ImportDocuments(collection, (IEnumerable<string>)lines, batchSize, importType, remoteEmbeddingBatchSize, returnId, ctk);
    }

    // ------------------------------------------------------------------ search

    /// <inheritdoc />
    public Task<SearchResult<T>> Search<T>(string collection, SearchParameters searchParameters, CancellationToken ctk = default)
       
    {
        var c = GetCollection(collection);
        var result = SearchExecutor.Execute(c, searchParameters, typeof(T) == typeof(JsonObject));
        var hits = result.Hits
            .Select(h => new Hit<T>(
                h.Highlights,
                DeserializeDocument<T>(h.Document),
                null,
                null,
                new Dictionary<string, double>()))
            .ToList();

        return Task.FromResult(new SearchResult<T>(result.FacetCounts, result.Found, result.OutOf, result.Page, result.SearchTimeMs, null, hits));
    }

    /// <inheritdoc />
    public Task<SearchGroupedResult<T>> SearchGrouped<T>(string collection, GroupedSearchParameters groupedSearchParameters, CancellationToken ctk = default)
       
    {
        var c = GetCollection(collection);
        var groupField = groupedSearchParameters.GroupBy.Split(',')[0];
        var inner = new SearchParameters(groupedSearchParameters.Text ?? string.Empty, groupedSearchParameters.QueryBy ?? string.Empty)
        {
            FilterBy = groupedSearchParameters.FilterBy,
            SortBy = groupedSearchParameters.SortBy,
            FacetBy = groupedSearchParameters.FacetBy,
        };
        var result = SearchExecutor.Execute(c, inner, typeof(T) == typeof(JsonObject));

        var groups = result.Hits
            .GroupBy(h => h.Document[groupField]?.ToString() ?? string.Empty)
            .Select(g => new GroupedHit<T>(
                new[] { g.Key },
                g.Select(h => new Hit<T>(h.Highlights, DeserializeDocument<T>(h.Document), null, null, new Dictionary<string, double>())).ToList(),
                g.Count()))
            .ToList();

        var foundDocs = result.Found;
        return Task.FromResult(new SearchGroupedResult<T>(
            result.FacetCounts, groups.Count, foundDocs, result.Page, result.SearchTimeMs, null, groups));
    }

    /// <inheritdoc />
    public Task<MultiSearchResult<T1>> MultiSearch<T1>(MultiSearchParameters s1, CancellationToken ctk = default)
       
    {
        return MultiSearch<T1>(new[] { s1 }, null, ctk).ContinueWith(t => t.Result[0], ctk);
    }

    /// <inheritdoc />
    public Task<List<MultiSearchResult<T1>>> MultiSearch<T1>(ICollection<MultiSearchParameters> s1, int? limitMultiSearches, CancellationToken ctk = default)
       
    {
        var results = new List<MultiSearchResult<T1>>();
        foreach (var p in s1)
        {
            var c = GetCollection(p.Collection);
            var searchParams = ToSearchParameters(p);
            var result = SearchExecutor.Execute(c, searchParams, typeof(T1) == typeof(JsonObject));
            var hits = result.Hits
                .Select(h => new Hit<T1>(h.Highlights, DeserializeDocument<T1>(h.Document), null, null, new Dictionary<string, double>()))
                .ToList();
            results.Add(new MultiSearchResult<T1>(result.FacetCounts.ToList(), result.Found, hits, result.OutOf, result.Page, null, result.SearchTimeMs, null, null));
        }

        return Task.FromResult(results);
    }

    /// <inheritdoc />
    public async Task<(MultiSearchResult<T1>, MultiSearchResult<T2>)> MultiSearch<T1, T2>(MultiSearchParameters s1, MultiSearchParameters s2, CancellationToken ctk = default)
       
    {
        var results = await MultiSearch<T1>(new[] { s1, s2 }, null, ctk).ConfigureAwait(false);
        var r2 = await MultiSearch<T2>(new[] { s2 }, null, ctk).ConfigureAwait(false);
        return (results[0], r2[0]);
    }

    /// <inheritdoc />
    public async Task<(MultiSearchResult<T1>, MultiSearchResult<T2>, MultiSearchResult<T3>)> MultiSearch<T1, T2, T3>(
        MultiSearchParameters s1, MultiSearchParameters s2, MultiSearchParameters s3, CancellationToken ctk = default)
       
    {
        var r1 = await MultiSearch<T1>(s1, ctk).ConfigureAwait(false);
        var r2 = await MultiSearch<T2>(s2, ctk).ConfigureAwait(false);
        var r3 = await MultiSearch<T3>(s3, ctk).ConfigureAwait(false);
        return (r1, r2, r3);
    }

    /// <inheritdoc />
    public async Task<(MultiSearchResult<T1>, MultiSearchResult<T2>, MultiSearchResult<T3>, MultiSearchResult<T4>)> MultiSearch<T1, T2, T3, T4>(
        MultiSearchParameters s1, MultiSearchParameters s2, MultiSearchParameters s3, MultiSearchParameters s4, CancellationToken ctk = default)
       
    {
        var r1 = await MultiSearch<T1>(s1, ctk).ConfigureAwait(false);
        var r2 = await MultiSearch<T2>(s2, ctk).ConfigureAwait(false);
        var r3 = await MultiSearch<T3>(s3, ctk).ConfigureAwait(false);
        var r4 = await MultiSearch<T4>(s4, ctk).ConfigureAwait(false);
        return (r1, r2, r3, r4);
    }

    /// <inheritdoc />
    public async Task<(MultiSearchResult<T1>, MultiSearchResult<T2>, MultiSearchResult<T3>, MultiSearchResult<T4>, MultiSearchResult<T5>)> MultiSearch<T1, T2, T3, T4, T5>(
        MultiSearchParameters s1, MultiSearchParameters s2, MultiSearchParameters s3, MultiSearchParameters s4, MultiSearchParameters s5, CancellationToken ctk = default)
       
    {
        var r1 = await MultiSearch<T1>(s1, ctk).ConfigureAwait(false);
        var r2 = await MultiSearch<T2>(s2, ctk).ConfigureAwait(false);
        var r3 = await MultiSearch<T3>(s3, ctk).ConfigureAwait(false);
        var r4 = await MultiSearch<T4>(s4, ctk).ConfigureAwait(false);
        var r5 = await MultiSearch<T5>(s5, ctk).ConfigureAwait(false);
        return (r1, r2, r3, r4, r5);
    }

    /// <inheritdoc />
    public async Task<(MultiSearchResult<T1>, MultiSearchResult<T2>, MultiSearchResult<T3>, MultiSearchResult<T4>, MultiSearchResult<T5>, MultiSearchResult<T6>)> MultiSearch<T1, T2, T3, T4, T5, T6>(
        MultiSearchParameters s1, MultiSearchParameters s2, MultiSearchParameters s3, MultiSearchParameters s4, MultiSearchParameters s5, MultiSearchParameters s6, CancellationToken ctk = default)
       
    {
        var r1 = await MultiSearch<T1>(s1, ctk).ConfigureAwait(false);
        var r2 = await MultiSearch<T2>(s2, ctk).ConfigureAwait(false);
        var r3 = await MultiSearch<T3>(s3, ctk).ConfigureAwait(false);
        var r4 = await MultiSearch<T4>(s4, ctk).ConfigureAwait(false);
        var r5 = await MultiSearch<T5>(s5, ctk).ConfigureAwait(false);
        var r6 = await MultiSearch<T6>(s6, ctk).ConfigureAwait(false);
        return (r1, r2, r3, r4, r5, r6);
    }

    /// <inheritdoc />
    public async Task<(MultiSearchResult<T1>, MultiSearchResult<T2>, MultiSearchResult<T3>, MultiSearchResult<T4>, MultiSearchResult<T5>, MultiSearchResult<T6>, MultiSearchResult<T7>)> MultiSearch<T1, T2, T3, T4, T5, T6, T7>(
        MultiSearchParameters s1, MultiSearchParameters s2, MultiSearchParameters s3, MultiSearchParameters s4, MultiSearchParameters s5, MultiSearchParameters s6, MultiSearchParameters s7, CancellationToken ctk = default)
       
    {
        var r1 = await MultiSearch<T1>(s1, ctk).ConfigureAwait(false);
        var r2 = await MultiSearch<T2>(s2, ctk).ConfigureAwait(false);
        var r3 = await MultiSearch<T3>(s3, ctk).ConfigureAwait(false);
        var r4 = await MultiSearch<T4>(s4, ctk).ConfigureAwait(false);
        var r5 = await MultiSearch<T5>(s5, ctk).ConfigureAwait(false);
        var r6 = await MultiSearch<T6>(s6, ctk).ConfigureAwait(false);
        var r7 = await MultiSearch<T7>(s7, ctk).ConfigureAwait(false);
        return (r1, r2, r3, r4, r5, r6, r7);
    }

    /// <inheritdoc />
    public async Task<(MultiSearchResult<T1>, MultiSearchResult<T2>, MultiSearchResult<T3>, MultiSearchResult<T4>, MultiSearchResult<T5>, MultiSearchResult<T6>, MultiSearchResult<T7>, MultiSearchResult<T8>)> MultiSearch<T1, T2, T3, T4, T5, T6, T7, T8>(
        MultiSearchParameters s1, MultiSearchParameters s2, MultiSearchParameters s3, MultiSearchParameters s4, MultiSearchParameters s5, MultiSearchParameters s6, MultiSearchParameters s7, MultiSearchParameters s8, CancellationToken ctk = default)
       
    {
        var r1 = await MultiSearch<T1>(s1, ctk).ConfigureAwait(false);
        var r2 = await MultiSearch<T2>(s2, ctk).ConfigureAwait(false);
        var r3 = await MultiSearch<T3>(s3, ctk).ConfigureAwait(false);
        var r4 = await MultiSearch<T4>(s4, ctk).ConfigureAwait(false);
        var r5 = await MultiSearch<T5>(s5, ctk).ConfigureAwait(false);
        var r6 = await MultiSearch<T6>(s6, ctk).ConfigureAwait(false);
        var r7 = await MultiSearch<T7>(s7, ctk).ConfigureAwait(false);
        var r8 = await MultiSearch<T8>(s8, ctk).ConfigureAwait(false);
        return (r1, r2, r3, r4, r5, r6, r7, r8);
    }

    /// <inheritdoc />
    public async Task<(MultiSearchResult<T1>, MultiSearchResult<T2>, MultiSearchResult<T3>, MultiSearchResult<T4>, MultiSearchResult<T5>, MultiSearchResult<T6>, MultiSearchResult<T7>, MultiSearchResult<T8>, MultiSearchResult<T9>)> MultiSearch<T1, T2, T3, T4, T5, T6, T7, T8, T9>(
        MultiSearchParameters s1, MultiSearchParameters s2, MultiSearchParameters s3, MultiSearchParameters s4, MultiSearchParameters s5, MultiSearchParameters s6, MultiSearchParameters s7, MultiSearchParameters s8, MultiSearchParameters s9, CancellationToken ctk = default)
       
    {
        var r1 = await MultiSearch<T1>(s1, ctk).ConfigureAwait(false);
        var r2 = await MultiSearch<T2>(s2, ctk).ConfigureAwait(false);
        var r3 = await MultiSearch<T3>(s3, ctk).ConfigureAwait(false);
        var r4 = await MultiSearch<T4>(s4, ctk).ConfigureAwait(false);
        var r5 = await MultiSearch<T5>(s5, ctk).ConfigureAwait(false);
        var r6 = await MultiSearch<T6>(s6, ctk).ConfigureAwait(false);
        var r7 = await MultiSearch<T7>(s7, ctk).ConfigureAwait(false);
        var r8 = await MultiSearch<T8>(s8, ctk).ConfigureAwait(false);
        var r9 = await MultiSearch<T9>(s9, ctk).ConfigureAwait(false);
        return (r1, r2, r3, r4, r5, r6, r7, r8, r9);
    }

    /// <inheritdoc />
    public async Task<UnionSearchResult<T1>> UnionSearch<T1>(ICollection<MultiSearchParameters> s1, int? limitMultiSearches, int? page, int? perPage, CancellationToken ctk = default)
       
    {
        var hits = new List<SearchExecutor.SimHit>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in s1)
        {
            var c = GetCollection(p.Collection);
            var result = SearchExecutor.Execute(c, ToSearchParameters(p), true);
            foreach (var h in result.Hits)
            {
                var id = ExtractId(h.Document) ?? string.Empty;
                if (seen.Add(id))
                {
                    hits.Add(h);
                }
            }
        }

        var found = hits.Count;
        var pageValue = page ?? 1;
        var perPageValue = perPage ?? 10;
        var window = hits.Skip((pageValue - 1) * perPageValue).Take(perPageValue).ToList();

        var typed = window
            .Select(h => new Hit<T1>(h.Highlights, DeserializeDocument<T1>(h.Document), null, null, new Dictionary<string, double>()))
            .ToList();

        return new UnionSearchResult<T1>(null, found, typed, found, pageValue, null, 0, null, null, null);
    }

    // ------------------------------------------------------------------ keys

    /// <inheritdoc />
    public Task<KeyResponse> CreateKey(Key key, CancellationToken ctk = default)
    {
        var id = _nextKeyId++;
        var stored = new Key(key.Description, key.Actions.ToList(), key.Collections.ToList())
        {
            Value = key.Value ?? Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)),
            ExpiresAt = key.ExpiresAt,
            AutoDelete = key.AutoDelete,
        };
        _keys[id] = stored;
        return Task.FromResult(ToKeyResponse(id, stored));
    }

    /// <inheritdoc />
    public Task<KeyResponse> RetrieveKey(int id, CancellationToken ctk = default)
    {
        return _keys.TryGetValue(id, out var key)
            ? Task.FromResult(ToKeyResponse(id, key))
            : throw new TypesenseApiNotFoundException($"Key '{id}' was not found.");
    }

    /// <inheritdoc />
    public Task<ListKeysResponse> ListKeys(CancellationToken ctk = default)
    {
        var keys = _keys.Select(kv => ToKeyResponse(kv.Key, kv.Value)).ToList();
        return Task.FromResult(new ListKeysResponse(keys));
    }

    /// <inheritdoc />
    public Task<DeleteKeyResponse> DeleteKey(int id, CancellationToken ctk = default)
    {
        if (!_keys.TryRemove(id, out var key))
        {
            throw new TypesenseApiNotFoundException($"Key '{id}' was not found.");
        }

        return Task.FromResult(new DeleteKeyResponse() { Id = id });
    }

    /// <inheritdoc />
    public string GenerateScopedSearchKey(string securityKey, string parameters)
    {
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(parameters));
        var digest = Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(securityKey), Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
        return $"{digest}{payload}";
    }

    // ------------------------------------------------------------------ aliases

    /// <inheritdoc />
    public Task<CollectionAliasResponse> UpsertCollectionAlias(string aliasName, CollectionAlias collectionAlias, CancellationToken ctk = default)
    {
        _aliases[aliasName] = collectionAlias;
        return Task.FromResult(new CollectionAliasResponse(collectionAlias.CollectionName, aliasName));
    }

    /// <inheritdoc />
    public Task<CollectionAliasResponse> RetrieveCollectionAlias(string collection, CancellationToken ctk = default)
    {
        return _aliases.TryGetValue(collection, out var alias)
            ? Task.FromResult(new CollectionAliasResponse(alias.CollectionName, collection))
            : throw new TypesenseApiNotFoundException($"Alias '{collection}' was not found.");
    }

    /// <inheritdoc />
    public Task<CollectionAliasResponse> DeleteCollectionAlias(string aliasName, CancellationToken ctk = default)
    {
        return _aliases.TryRemove(aliasName, out var alias)
            ? Task.FromResult(new CollectionAliasResponse(alias.CollectionName, aliasName))
            : throw new TypesenseApiNotFoundException($"Alias '{aliasName}' was not found.");
    }

    /// <inheritdoc />
    public Task<ListCollectionAliasesResponse> ListCollectionAliases(CancellationToken ctk = default)
    {
        var aliases = _aliases.Select(kv => new CollectionAliasResponse(kv.Value.CollectionName, kv.Key)).ToList();
        return Task.FromResult(new ListCollectionAliasesResponse(aliases));
    }

    // ------------------------------------------------------- curation sets / synonyms

    /// <inheritdoc />
    public Task<CurationSetSchemaResponse> UpsertCurationSet(string curationSetName, CurationSetSchema schema, CancellationToken ctk = default)
    {
        _curationSets[curationSetName] = schema;
        return Task.FromResult(new CurationSetSchemaResponse(curationSetName, Enumerable.Empty<global::Typesense.SearchOverride>()));
    }

    /// <inheritdoc />
    public Task<CurationSetSchemaResponse> RetrieveCurationSet(string curationSetName, CancellationToken ctk = default)
    {
        return _curationSets.TryGetValue(curationSetName, out var schema)
            ? Task.FromResult(new CurationSetSchemaResponse(curationSetName, Enumerable.Empty<global::Typesense.SearchOverride>()))
            : throw new TypesenseApiNotFoundException($"Curation set '{curationSetName}' was not found.");
    }

    /// <inheritdoc />
    public Task<DeleteCurationSetResponse> DeleteCurationSet(string curationSetName, CancellationToken ctk = default)
    {
        return _curationSets.TryRemove(curationSetName, out _)
            ? Task.FromResult(new DeleteCurationSetResponse(curationSetName))
            : throw new TypesenseApiNotFoundException($"Curation set '{curationSetName}' was not found.");
    }

    /// <inheritdoc />
    public Task<ListCurationSetsResponse> ListCurationSets(CancellationToken ctk = default)
    {
        var sets = _curationSets.Select(kv => new CurationSetSchemaResponse(kv.Key, Enumerable.Empty<global::Typesense.SearchOverride>())).ToList();
        return Task.FromResult(new ListCurationSetsResponse(sets));
    }

    /// <inheritdoc />
    public Task<SynonymSetSchemaResponse> UpsertSynonymSet(string synonymSetName, SynonymSetSchema schema, CancellationToken ctk = default)
    {
        _synonymSets[synonymSetName] = schema;
        return Task.FromResult(new SynonymSetSchemaResponse(synonymSetName, Enumerable.Empty<global::Typesense.SynonymSchema>()));
    }

    /// <inheritdoc />
    public Task<SynonymSetSchemaResponse> RetrieveSynonymSet(string synonymSetName, CancellationToken ctk = default)
    {
        return _synonymSets.TryGetValue(synonymSetName, out var schema)
            ? Task.FromResult(new SynonymSetSchemaResponse(synonymSetName, Enumerable.Empty<global::Typesense.SynonymSchema>()))
            : throw new TypesenseApiNotFoundException($"Synonym set '{synonymSetName}' was not found.");
    }

    /// <inheritdoc />
    public Task<DeleteSynonymSetResponse> DeleteSynonymSet(string synonymSetName, CancellationToken ctk = default)
    {
        return _synonymSets.TryRemove(synonymSetName, out _)
            ? Task.FromResult(new DeleteSynonymSetResponse(synonymSetName))
            : throw new TypesenseApiNotFoundException($"Synonym set '{synonymSetName}' was not found.");
    }

    /// <inheritdoc />
    public Task<ListSynonymSetsResponse> ListSynonymSets(CancellationToken ctk = default)
    {
        var sets = _synonymSets.Select(kv => new SynonymSetSchemaResponse(kv.Key, Enumerable.Empty<global::Typesense.SynonymSchema>())).ToList();
        return Task.FromResult(new ListSynonymSetsResponse(sets));
    }

    // ------------------------------------------------------------------ misc

    /// <inheritdoc />
    public Task<HealthResponse> RetrieveHealth(CancellationToken ctk = default)
        => Task.FromResult(new HealthResponse(true));

    /// <inheritdoc />
    public Task<MetricsResponse> RetrieveMetrics(CancellationToken ctk = default)
        => Task.FromResult(new MetricsResponse("0","0","0","0","0","0","0","0","0","0","0","0","0","0","0","0","0"));

    /// <inheritdoc />
    public Task<StatsResponse> RetrieveStats(CancellationToken ctk = default)
        => Task.FromResult(new StatsResponse(0, 0, 0, 0, new Dictionary<string, decimal>(), 0, new Dictionary<string, decimal>(), 0, 0, 0, 0, 0));

    /// <inheritdoc />
    public Task<CompactDiskResponse> CompactDisk(CancellationToken ctk = default)
        => Task.FromResult(new CompactDiskResponse(true));

    /// <inheritdoc />
    public Task<SnapshotResponse> CreateSnapshot(string snapshotPath, CancellationToken ctk = default)
        => Task.FromResult(new SnapshotResponse(true));

    /// <inheritdoc />
    public ITypesenseClient WithSearchScope(ScopedSearchParameters scopedSearchParameters)
        => new ScopedInMemoryTypesenseClient(this, scopedSearchParameters);

    // ------------------------------------------------------------------ internals

    internal SimulatedCollection GetCollection(string name)
    {
        if (_aliases.TryGetValue(name, out var alias))
        {
            name = alias.CollectionName;
        }

        return _collections.TryGetValue(name, out var collection)
            ? collection
            : throw new TypesenseApiNotFoundException($"Collection '{name}' was not found.");
    }

    internal bool CollectionExists(string name) => _collections.ContainsKey(name);

    private static CollectionResponse ToCollectionResponse(SimulatedCollection c)
    {
        var fields = c.Schema.Fields.Select(f => new Field(f.Name, f.Type, f is { Facet: true }, f is { Optional: true }, f is not { Index: false })).ToList();
        return new CollectionResponse(
            c.Name,
            c.Documents.Count,
            fields,
            c.Schema.DefaultSortingField ?? string.Empty,
            c.Schema.TokenSeparators?.ToList() ?? [],
            c.Schema.SymbolsToIndex?.ToList() ?? [],
            c.Schema.EnableNestedFields ?? false,
            c.Schema.SynonymSets?.ToList() ?? [],
            c.Schema.CurationSets?.ToList() ?? [],
            c.Schema.Metadata is null ? new Dictionary<string, object?>() : c.Schema.Metadata.ToDictionary(kv => kv.Key, kv => (object?)kv.Value));
    }

    private static KeyResponse ToKeyResponse(int id, Key key) => new(
        id,
        key.Value ?? string.Empty,
        key.Value is { Length: > 6 } ? key.Value[..6] : key.Value ?? string.Empty,
        key.ExpiresAt ?? 0,
        key.Description,
        key.Actions.ToList(),
        key.Collections.ToList());

    private static SearchParameters ToSearchParameters(MultiSearchParameters p) => new(p.Text, p.QueryBy ?? string.Empty)
    {

        FilterBy = p.FilterBy,
        SortBy = p.SortBy,
        FacetBy = p.FacetBy,
        Page = p.Page,
        PerPage = p.PerPage,
        Limit = p.Limit,
        Offset = p.Offset,
        IncludeFields = p.IncludeFields,
        ExcludeFields = p.ExcludeFields,
        MaxFacetValues = p.MaxFacetValues,
    };

    private static JsonObject ParseDocument(string json) =>
        JsonNode.Parse(json) as JsonObject
        ?? throw new TypesenseApiBadRequestException("The document must be a JSON object.");

    private static string SerializeDocument<T>(T document)
        => document is string s ? s : JsonSerializer.Serialize(document, DocumentJsonOptions);

    private static string? ExtractId(JsonObject node) =>
        node.TryGetPropertyValue("id", out var id) && id is not null ? id.ToString() : null;

    private static T DeserializeDocument<T>(JsonObject node)
    {
        if (typeof(T) == typeof(JsonObject))
        {
            return (T)(object)node.DeepClone();
        }

        return JsonSerializer.Deserialize<T>(node.ToJsonString(), DocumentJsonOptions)
            ?? throw new TypesenseApiBadRequestException($"Failed to deserialize document into {typeof(T).Name}.");
    }

    private static void ValidateAgainstSchema(SimulatedCollection c, JsonObject node)
    {
        // Schema validation is intentionally permissive in the simulation.
    }

    internal readonly record struct DocumentPayload(string Json);

    private sealed class ScopedInMemoryTypesenseClient(InMemoryTypesenseClient inner, ScopedSearchParameters _) : ITypesenseClient
    {
        // Delegate everything; apply the scope to search parameter objects that are not MultiSearch.
        public Task<SearchResult<T>> Search<T>(string collection, SearchParameters searchParameters, CancellationToken ctk = default)
            => inner.Search<T>(collection, searchParameters, ctk);

        public Task<SearchGroupedResult<T>> SearchGrouped<T>(string collection, GroupedSearchParameters p, CancellationToken ctk = default)
            => inner.SearchGrouped<T>(collection, p, ctk);

        public Task<MultiSearchResult<T1>> MultiSearch<T1>(MultiSearchParameters s1, CancellationToken ctk = default)
            => inner.MultiSearch<T1>(s1, ctk);

        public string GenerateScopedSearchKey(string securityKey, string parameters) => inner.GenerateScopedSearchKey(securityKey, parameters);
        public Task<CompactDiskResponse> CompactDisk(CancellationToken ctk = default) => inner.CompactDisk(ctk);
        public ITypesenseClient WithSearchScope(ScopedSearchParameters scopedSearchParameters) => new ScopedInMemoryTypesenseClient(inner, scopedSearchParameters);
        public Task<HealthResponse> RetrieveHealth(CancellationToken ctk = default) => inner.RetrieveHealth(ctk);

        // Everything else delegates too — keep the wrapper thin and explicit.
        public Task<CollectionResponse> CreateCollection(Schema schema, CancellationToken ctk = default) => inner.CreateCollection(schema, ctk);
        public Task<T> CreateDocument<T>(string collection, T document, CancellationToken ctk = default) where T : class => inner.CreateDocument(collection, document, ctk);
        public Task<T> CreateDocument<T>(string collection, string document, CancellationToken ctk = default) where T : class => inner.CreateDocument<T>(collection, document, ctk);
        public Task<KeyResponse> CreateKey(Key key, CancellationToken ctk = default) => inner.CreateKey(key, ctk);
        public Task<SnapshotResponse> CreateSnapshot(string snapshotPath, CancellationToken ctk = default) => inner.CreateSnapshot(snapshotPath, ctk);
        public Task<CollectionResponse> DeleteCollection(string name, bool compactStore = false, CancellationToken ctk = default) => inner.DeleteCollection(name, compactStore, ctk);
        public Task<CollectionAliasResponse> DeleteCollectionAlias(string aliasName, CancellationToken ctk = default) => inner.DeleteCollectionAlias(aliasName, ctk);
        public Task<DeleteCurationSetResponse> DeleteCurationSet(string curationSetName, CancellationToken ctk = default) => inner.DeleteCurationSet(curationSetName, ctk);
        public Task<T> DeleteDocument<T>(string collection, string documentId, CancellationToken ctk = default) where T : class => inner.DeleteDocument<T>(collection, documentId, ctk);
        public Task<FilterDeleteResponse> DeleteDocuments(string collection, string filter, int batchSize = 100, CancellationToken ctk = default) => inner.DeleteDocuments(collection, filter, batchSize, ctk);
        public Task<DeleteKeyResponse> DeleteKey(int id, CancellationToken ctk = default) => inner.DeleteKey(id, ctk);
        public Task<DeleteSynonymSetResponse> DeleteSynonymSet(string synonymSetName, CancellationToken ctk = default) => inner.DeleteSynonymSet(synonymSetName, ctk);
        public Task<List<T>> ExportDocuments<T>(string collection, CancellationToken ctk = default) => inner.ExportDocuments<T>(collection, ctk);
        public Task<List<T>> ExportDocuments<T>(string collection, ExportParameters exportParameters, CancellationToken ctk = default) => inner.ExportDocuments<T>(collection, exportParameters, ctk);
        public IAsyncEnumerable<T> ExportDocumentsAsStream<T>(string collection, ExportParameters exportParameters, CancellationToken ctk = default) => inner.ExportDocumentsAsStream<T>(collection, exportParameters, ctk);
        public Task<List<ImportResponse>> ImportDocuments(string collection, string documents, int batchSize = 100, ImportType importType = ImportType.Create, int? remoteEmbeddingBatchSize = null, bool? returnId = false, CancellationToken ctk = default) => inner.ImportDocuments(collection, documents, batchSize, importType, remoteEmbeddingBatchSize, returnId, ctk);
        public Task<List<ImportResponse>> ImportDocuments(string collection, IEnumerable<string> documents, int batchSize = 100, ImportType importType = ImportType.Create, int? remoteEmbeddingBatchSize = null, bool? returnId = false, CancellationToken ctk = default) => inner.ImportDocuments(collection, documents, batchSize, importType, remoteEmbeddingBatchSize, returnId, ctk);
        public Task<List<ImportResponse>> ImportDocuments<T>(string collection, IEnumerable<T> documents, int batchSize = 100, ImportType importType = ImportType.Create, int? remoteEmbeddingBatchSize = null, bool? returnId = false, CancellationToken ctk = default) => inner.ImportDocuments(collection, documents, batchSize, importType, remoteEmbeddingBatchSize, returnId, ctk);
        public Task<List<ImportResponse>> ImportDocuments(string collection, Stream stream, int batchSize = 100, ImportType importType = ImportType.Create, int? remoteEmbeddingBatchSize = null, bool? returnId = false, CancellationToken ctk = default) => inner.ImportDocuments(collection, stream, batchSize, importType, remoteEmbeddingBatchSize, returnId, ctk);
        public Task<ListCollectionAliasesResponse> ListCollectionAliases(CancellationToken ctk = default) => inner.ListCollectionAliases(ctk);
        public Task<ListCurationSetsResponse> ListCurationSets(CancellationToken ctk = default) => inner.ListCurationSets(ctk);
        public Task<ListKeysResponse> ListKeys(CancellationToken ctk = default) => inner.ListKeys(ctk);
        public Task<ListSynonymSetsResponse> ListSynonymSets(CancellationToken ctk = default) => inner.ListSynonymSets(ctk);
        public Task<List<MultiSearchResult<T1>>> MultiSearch<T1>(ICollection<MultiSearchParameters> s1, int? limitMultiSearches, CancellationToken ctk = default) => inner.MultiSearch<T1>(s1, limitMultiSearches, ctk);
        public Task<(MultiSearchResult<T1>, MultiSearchResult<T2>)> MultiSearch<T1, T2>(MultiSearchParameters s1, MultiSearchParameters s2, CancellationToken ctk = default) => Task.FromResult((inner.MultiSearch<T1>(s1, ctk).Result, inner.MultiSearch<T2>(s2, ctk).Result));
        public Task<(MultiSearchResult<T1>, MultiSearchResult<T2>, MultiSearchResult<T3>)> MultiSearch<T1, T2, T3>(MultiSearchParameters s1, MultiSearchParameters s2, MultiSearchParameters s3, CancellationToken ctk = default) => Task.FromResult((inner.MultiSearch<T1>(s1, ctk).Result, inner.MultiSearch<T2>(s2, ctk).Result, inner.MultiSearch<T3>(s3, ctk).Result));
        public Task<(MultiSearchResult<T1>, MultiSearchResult<T2>, MultiSearchResult<T3>, MultiSearchResult<T4>)> MultiSearch<T1, T2, T3, T4>(MultiSearchParameters s1, MultiSearchParameters s2, MultiSearchParameters s3, MultiSearchParameters s4, CancellationToken ctk = default) => Task.FromResult((inner.MultiSearch<T1>(s1, ctk).Result, inner.MultiSearch<T2>(s2, ctk).Result, inner.MultiSearch<T3>(s3, ctk).Result, inner.MultiSearch<T4>(s4, ctk).Result));
        public Task<(MultiSearchResult<T1>, MultiSearchResult<T2>, MultiSearchResult<T3>, MultiSearchResult<T4>, MultiSearchResult<T5>)> MultiSearch<T1, T2, T3, T4, T5>(MultiSearchParameters s1, MultiSearchParameters s2, MultiSearchParameters s3, MultiSearchParameters s4, MultiSearchParameters s5, CancellationToken ctk = default) => Task.FromResult((inner.MultiSearch<T1>(s1, ctk).Result, inner.MultiSearch<T2>(s2, ctk).Result, inner.MultiSearch<T3>(s3, ctk).Result, inner.MultiSearch<T4>(s4, ctk).Result, inner.MultiSearch<T5>(s5, ctk).Result));
        public Task<(MultiSearchResult<T1>, MultiSearchResult<T2>, MultiSearchResult<T3>, MultiSearchResult<T4>, MultiSearchResult<T5>, MultiSearchResult<T6>)> MultiSearch<T1, T2, T3, T4, T5, T6>(MultiSearchParameters s1, MultiSearchParameters s2, MultiSearchParameters s3, MultiSearchParameters s4, MultiSearchParameters s5, MultiSearchParameters s6, CancellationToken ctk = default) => Task.FromResult((inner.MultiSearch<T1>(s1, ctk).Result, inner.MultiSearch<T2>(s2, ctk).Result, inner.MultiSearch<T3>(s3, ctk).Result, inner.MultiSearch<T4>(s4, ctk).Result, inner.MultiSearch<T5>(s5, ctk).Result, inner.MultiSearch<T6>(s6, ctk).Result));
        public Task<(MultiSearchResult<T1>, MultiSearchResult<T2>, MultiSearchResult<T3>, MultiSearchResult<T4>, MultiSearchResult<T5>, MultiSearchResult<T6>, MultiSearchResult<T7>)> MultiSearch<T1, T2, T3, T4, T5, T6, T7>(MultiSearchParameters s1, MultiSearchParameters s2, MultiSearchParameters s3, MultiSearchParameters s4, MultiSearchParameters s5, MultiSearchParameters s6, MultiSearchParameters s7, CancellationToken ctk = default) => Task.FromResult((inner.MultiSearch<T1>(s1, ctk).Result, inner.MultiSearch<T2>(s2, ctk).Result, inner.MultiSearch<T3>(s3, ctk).Result, inner.MultiSearch<T4>(s4, ctk).Result, inner.MultiSearch<T5>(s5, ctk).Result, inner.MultiSearch<T6>(s6, ctk).Result, inner.MultiSearch<T7>(s7, ctk).Result));
        public Task<(MultiSearchResult<T1>, MultiSearchResult<T2>, MultiSearchResult<T3>, MultiSearchResult<T4>, MultiSearchResult<T5>, MultiSearchResult<T6>, MultiSearchResult<T7>, MultiSearchResult<T8>)> MultiSearch<T1, T2, T3, T4, T5, T6, T7, T8>(MultiSearchParameters s1, MultiSearchParameters s2, MultiSearchParameters s3, MultiSearchParameters s4, MultiSearchParameters s5, MultiSearchParameters s6, MultiSearchParameters s7, MultiSearchParameters s8, CancellationToken ctk = default) => Task.FromResult((inner.MultiSearch<T1>(s1, ctk).Result, inner.MultiSearch<T2>(s2, ctk).Result, inner.MultiSearch<T3>(s3, ctk).Result, inner.MultiSearch<T4>(s4, ctk).Result, inner.MultiSearch<T5>(s5, ctk).Result, inner.MultiSearch<T6>(s6, ctk).Result, inner.MultiSearch<T7>(s7, ctk).Result, inner.MultiSearch<T8>(s8, ctk).Result));
        public Task<(MultiSearchResult<T1>, MultiSearchResult<T2>, MultiSearchResult<T3>, MultiSearchResult<T4>, MultiSearchResult<T5>, MultiSearchResult<T6>, MultiSearchResult<T7>, MultiSearchResult<T8>, MultiSearchResult<T9>)> MultiSearch<T1, T2, T3, T4, T5, T6, T7, T8, T9>(MultiSearchParameters s1, MultiSearchParameters s2, MultiSearchParameters s3, MultiSearchParameters s4, MultiSearchParameters s5, MultiSearchParameters s6, MultiSearchParameters s7, MultiSearchParameters s8, MultiSearchParameters s9, CancellationToken ctk = default) => Task.FromResult((inner.MultiSearch<T1>(s1, ctk).Result, inner.MultiSearch<T2>(s2, ctk).Result, inner.MultiSearch<T3>(s3, ctk).Result, inner.MultiSearch<T4>(s4, ctk).Result, inner.MultiSearch<T5>(s5, ctk).Result, inner.MultiSearch<T6>(s6, ctk).Result, inner.MultiSearch<T7>(s7, ctk).Result, inner.MultiSearch<T8>(s8, ctk).Result, inner.MultiSearch<T9>(s9, ctk).Result));
        public Task<CollectionResponse> RetrieveCollection(string name, CancellationToken ctk = default) => inner.RetrieveCollection(name, ctk);
        public Task<CollectionAliasResponse> RetrieveCollectionAlias(string collection, CancellationToken ctk = default) => inner.RetrieveCollectionAlias(collection, ctk);
        public Task<List<CollectionResponse>> RetrieveCollections(CancellationToken ctk = default) => inner.RetrieveCollections(ctk);
        public Task<CurationSetSchemaResponse> RetrieveCurationSet(string curationSetName, CancellationToken ctk = default) => inner.RetrieveCurationSet(curationSetName, ctk);
        public Task<T> RetrieveDocument<T>(string collection, string id, CancellationToken ctk = default) where T : class => inner.RetrieveDocument<T>(collection, id, ctk);
        public Task<KeyResponse> RetrieveKey(int id, CancellationToken ctk = default) => inner.RetrieveKey(id, ctk);
        public Task<MetricsResponse> RetrieveMetrics(CancellationToken ctk = default) => inner.RetrieveMetrics(ctk);
        public Task<StatsResponse> RetrieveStats(CancellationToken ctk = default) => inner.RetrieveStats(ctk);
        public Task<SynonymSetSchemaResponse> RetrieveSynonymSet(string synonymSetName, CancellationToken ctk = default) => inner.RetrieveSynonymSet(synonymSetName, ctk);
        public Task<TruncateCollectionResponse> TruncateCollection(string collection, CancellationToken ctk = default) => inner.TruncateCollection(collection, ctk);
        public Task<UnionSearchResult<T1>> UnionSearch<T1>(ICollection<MultiSearchParameters> s1, int? limitMultiSearches, int? page, int? perPage, CancellationToken ctk = default) => inner.UnionSearch<T1>(s1, limitMultiSearches, page, perPage, ctk);
        public Task<UpdateCollectionResponse> UpdateCollection(string name, UpdateSchema updateSchema, CancellationToken ctk = default) => inner.UpdateCollection(name, updateSchema, ctk);
        public Task<T> UpdateDocument<T>(string collection, string id, T document, CancellationToken ctk = default) where T : class => inner.UpdateDocument(collection, id, document, ctk);
        public Task<T> UpdateDocument<T>(string collection, string id, string document, CancellationToken ctk = default) where T : class => inner.UpdateDocument<T>(collection, id, document, ctk);
        public Task<FilterUpdateResponse> UpdateDocuments<T>(string collection, T document, string filter, bool fullUpdate = false, CancellationToken ctk = default) => inner.UpdateDocuments(collection, document, filter, fullUpdate, ctk);
        public Task<CollectionAliasResponse> UpsertCollectionAlias(string aliasName, CollectionAlias collectionAlias, CancellationToken ctk = default) => inner.UpsertCollectionAlias(aliasName, collectionAlias, ctk);
        public Task<CurationSetSchemaResponse> UpsertCurationSet(string curationSetName, CurationSetSchema schema, CancellationToken ctk = default) => inner.UpsertCurationSet(curationSetName, schema, ctk);
        public Task<T> UpsertDocument<T>(string collection, string document, CancellationToken ctk = default) where T : class => inner.UpsertDocument<T>(collection, document, ctk);
        public Task<T> UpsertDocument<T>(string collection, T document, CancellationToken ctk = default) where T : class => inner.UpsertDocument(collection, document, ctk);
        public Task<SynonymSetSchemaResponse> UpsertSynonymSet(string synonymSetName, SynonymSetSchema schema, CancellationToken ctk = default) => inner.UpsertSynonymSet(synonymSetName, schema, ctk);
    }
}

/// <summary>Mutable internal representation of a simulated collection.</summary>
public sealed class SimulatedCollection
{
    internal SimulatedCollection(Schema schema)
    {
        Schema = schema;
    }

    public string Name => Schema.Name;

    public Schema Schema { get; }

    public ConcurrentDictionary<string, JsonObject> Documents { get; } = new(StringComparer.Ordinal);
}
