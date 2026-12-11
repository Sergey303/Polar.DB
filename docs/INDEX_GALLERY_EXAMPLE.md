# Indexed galleries of people and organizations

Working sample: [PhotoReflectionPagingScenario.cs](../samples/GetStarted.TypedDbSet/PhotoReflectionPagingScenario.cs).
Run:
```sh
dotnet run --project samples/GetStarted.TypedDbSet -- --gallery
```
This is a runnable Polar.DB demonstration with synthetic, already authorized input,
not a patch to the deployed Factograph application.

## Existing Factograph semantics

[SemanticPhotoCollector](https://github.com/Sergey303/Polar.Factograph/blob/main/src/Polar.Factograph.Application/SemanticPhotoCollector.cs)
traverses inverse reflected edges to Reflection resources, then in-document edges
to PhotoDocument resources. It deduplicates document IDs, prefers the earliest
known reflection date when several reflections point to one document, and falls
back to the document date. It derives organization/collection context and sorts
all cards by date (missing last), context and name.

A photo date belongs to the joined relation/document, not to the entity row.
A sorting index on raw triples alone cannot implement the requested order.

## Derived table

One row per canonical entity + photo in a particular immutable index generation
and authorization scope, not one row per reflection. Store the normalized
date key separately from the human-readable date (reuse Factograph's
SemanticDateParser). A missing-date flag sorts unknown dates last.
The sample uses photo ID as a deterministic tie-breaker instead of the current
context/name tie-breakers. For exact legacy order add the authorized context
and name sort keys and reproduce the existing collation before PhotoId.
Keep document bytes and detailed card data outside the association table.

```csharp
public sealed record GalleryLink(
    string Key, string EntityId, string PhotoId,
    int MissingDate, string SortDate, string DisplayDate);

using var links = new DbSet<GalleryLink>(path, o => o
    .Name("photo-links")
    .UseKey(x => x.Key)
    .UseIndex("date", x => x.SortDate)
    .UseCompoundIndex("gallery", i => i
        .By(x => x.EntityId)
        .ThenBy(x => x.MissingDate)
        .ThenBy(x => x.SortDate)
        .ThenBy(x => x.PhotoId)));
```

A single compound key serves both the entity filter and the ordering.
Its matching rows form a contiguous range; there is no per-query sort.
```csharp
var gallery = links.Index("gallery").Equal(canonicalEntityId);
var page = gallery.PageWithTotal(offset: 10000, limit: 40);
var cards = page.Items.Select(link => photos.GetByKey(link.PhotoId)).ToArray();
```
Only page rows are materialized, then only those photo records are loaded.
The first use of a query index scans the association table and builds key/offset
arrays in memory; later prefix pages use two binary searches and direct rank
access, O(log N + K) index operations and K association reads, plus K document
lookups. Total is the range length. The sample does not measure disk I/O.
Arbitrary composed filters may require a materialized offset set; Prepare()
allows reuse until the next table mutation.

## Integration boundary

- Build from a consistent FOG/index generation, with canonical IDs resolved.
- Filter both bridge type/edges, resource and photo visibility before deriving
  rows, selecting a date or counting. A globally selected earliest date can
  disclose an inaccessible reflection; filtering only the final photo is unsafe.
- Do not create one persistent index per user blindly. In a first integration,
  build/cache a projection for a generation + equivalent visibility scope +
  language (if order/context depends on language); scope-specific projection
  construction and cache sizing are open engineering decisions.
- Prefer a separate proposed endpoint
  GET /api/resources/photos?id=...&offset=0&limit=40&lang=ru.
  Server resolves scope, checks root visibility, caps limit, returns
  generation, offset, total, items. If generation/scope changes during
  navigation, restart paging. Existing compact portrait stays independent.
- Render only the returned cards, load preview image URLs lazily; subsequent
  pages or jumps call the endpoint with the corresponding offset.
- Existing semantic page/entries paths are not changed by this sample.
  Production implementation needs projection build/invalidation, integration
  tests against SemanticPhotoCollector, ACL tests, memory/latency measurements.

## Independent composition example

```csharp
var selection = links.Index("gallery").Equal(canonicalEntityId)
    .Intersect(links.Index("date").Between("1940-01-01", "1950-12-31"));
var prepared = selection.Prepare();
var first = prepared.Page(0, 40);
var next = prepared.Page(40, 40);
```

The date interval is inclusive by default. Unknown dates are represented by
an empty sort key and are excluded by this interval. The intersection happens
on same-table offsets; no full rows are loaded for the set operation.
A prepared selection is rejected after a table append, not silently reused.
