# Index composition API: initial implementation and future design

Status: initial typed implementation; remaining research is explicitly deferred.
Target semantics and acceptance criteria: [indexed query contract v1](INDEX_QUERY_CONTRACT.md) and [implementation gates](INDEX_QUERY_ACCEPTANCE.md).
See [workload catalog](INDEX_WORKLOAD_CATALOG.md) and [gallery example](INDEX_GALLERY_EXAMPLE.md). Preserve existing low-level Polar.Universal API and
typed UseKey/UseExternalKey/Find semantics. Do not implement SQL or IQueryable yet.

## What already exists

IDbSet<T>.Find(expression,value) returns IReadOnlyList<T>; All materializes too.
DbSetOptions.UseExternalKey accepts a single field. DbSet lazily builds indexes
under DbSetGate; ExternalKeyIndex<T> stores sorted keys and offsets and currently
reads base rows in GetManyByValue. UIndex supports ordered pages and sparse rank
corrections (d2137b1). These are separate implementations: bridge capabilities,
do not replace typed ExternalKeyIndex indiscriminately. Existing typed Append
rejects duplicate keys; update/delete semantics belong to USequence for now.

## 1. Declare indexes once, independently of queries

Typed API (names identify declarations; initial implementation is in-memory):
```csharp
using var triples = new DbSet<PolarDbTripleRow>(path, o => o
    .Name("triples")
    .UseKey(x => x.TripleId)
    .UseExternalKey(x => x.Subject) // existing compatibility
    .UseIndex("predicate", x => x.Predicate)
    .UseIndex("kind", x => x.ObjectKind)
    .UseIndex("object", x => x.ObjectValue)
    .UseIndex("cassette", x => x.SourceCassetteId)
    .UseCompoundIndex("inverse-order", i => i
        .By(x => x.Predicate)
        .ThenBy(x => x.Subject)
        .ThenBy(x => x.TripleId)));
```
Prefer a fluent definition builder for multi-field order, not synthetic strings:
```csharp
o.UseCompoundIndex("inverse-order", i => i
    .By(x => x.Predicate)
    .ThenBy(x => x.Subject)
    .ThenBy(x => x.TripleId));
o.UseCompoundIndex("predicate-object", i => i
    .By(x => x.Predicate)
    .ThenBy(x => x.ObjectKind)
    .ThenBy(x => x.ObjectValue));
```
A sorted scalar index can serve equality/range/order; do not duplicate files
just to call it filter vs sort. Allow explicit offset-only order storage vs
key+offset storage; physical choice separate from logical definition.
Names, key shape, comparer/collation, null policy, direction and version must
be validated on reopen. First support field selectors; derived selectors later
need explicit semantic version. Partial/multivalued indexes need explicit
coverage and duplicate semantics. Do not reuse a partial order for all rows.

## 2. Compose query specifications, not materialized lists

Implemented user syntax with typed expressions:
```csharp
var q = triples.Query()
    .Equal(x => x.ObjectValue, resourceId)
    .Equal(x => x.ObjectKind, iri)
    .In(x => x.SourceCassetteId, allowedCassetteIds)
    .OrderByIndex("inverse-order");
var page = q.Page(offset: 10000, limit: 50);
long total = q.Count(); // optional, may be expensive
```
Each chained predicate is AND; OR uses explicit grouped clauses:
```csharp
var q = people.Query()
    .In(x => x.City, cities)
    .Between(x => x.Age, 20, 40)
    .OrGroup(g => g.Equal(x => x.Status, active)
                   .Equal(x => x.Status, pending))
    .OrderByIndex("name-id");
```
OrGroup children are OR, group is AND with preceding clauses.
Use explicit bounds/inclusion flags for range. Empty IN is empty, not wildcard.
Count counts distinct current rows after filters, before page. Default tie
order: explicit primary key when stable across compaction is needed.
Page returns bounded materialized typed records under the table gate; query spec
is immutable and reusable; Count+Page separately may see different versions.
PageWithTotal runs under one gate. Do not hold a lock across user code
or return raw mutable-stream iterators from DbSet. Use bounded streaming/batches
as a separate API with explicit consistency semantics.

## 3. Explicit composition

```csharp
// Scoped to a single table; offsets remain internal.
var candidates = triples.Index("object").Equal(resourceId)
    .Intersect(triples.Index("kind").Equal(iri))
    .Intersect(triples.Index("cassette").In(allowedCassetteIds));
var ordered = candidates.OrderByIndex("inverse-order");
var rows = ordered.Page(10000, 50);
```
Set identity: same-table current physical offset, never a key from another
table. Validate table identity, index coverage and generation; invalidate on
mutation. At cross-table boundaries project stable primary keys and join.
Represent membership, enumeration and optional count/cardinality separately;
hash sets or sorted offset lists are strategies, not mandatory representations.
Raw offsets are internal or scoped to a read session, not durable application IDs.
An exact count can avoid row decoding only if all indexed predicates and
visibility have been validated. Do not page before filtering or deduplication.

## 4. Repeated queries / real class listing

For W2, a resource projection with ResourceId, type(s), visible name and
cassette is useful only if it preserves access-specific name/type semantics.
First query existing triples -> distinct subjects -> authorized summaries;
then compare a projected table with suitable scope and invalidation.
Do not pretend sorting triples is equivalent to sorting resources.

## 5. Implemented scope and future research

Implemented: named scalar/compound field indexes; equality/prefix/range/IN;
AND/OR/EXCEPT; order, count, page/total, Prepare and Explain. Current indexes
store key+offset arrays in RAM and lazy-build on first use. Append deltas are
kept separately and sparse rank corrections are prepared on next read. See
[dynamic contract](INDEX_DYNAMIC_CONTRACT.md) and [D1 append implementation](INDEX_DYNAMIC_APPEND.md). They are rebuilt after reopen, not persisted; the old external-key
indexes and UIndex storage are unchanged. Strings use ordinal comparison,
non-null supported scalar fields, ascending/descending, one key per row.
Execution is serialized under the DbSet write gate for lazy index publication.
Explain describes evaluated range vs materialized offsets, not an optimizer.
Prepared results are invalidated by append. Arbitrary order may build a reverse
rank map proportional to the full order index. No automatic planner yet.

Future work: persistent derived snapshots/checkpoint validation, reuse of
ExternalKeyIndex and UIndex sparse rank correction, custom collation and
partial/multivalued keys, optimizer, joins, cancellation, prepared-cache policy,
large-data experiments. See workload catalog for the separate research plan.
No SQL/IQueryable. Do not add permanent compound indexes for every combination.
