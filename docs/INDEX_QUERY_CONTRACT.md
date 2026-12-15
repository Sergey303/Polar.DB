# Indexed query contract v1 (proposed normative design)

Status: design, not an implemented API. Baseline: 7f398b5. See [existing API](INDEX_COMPOSITION_API_DESIGN.md) and [acceptance plan](INDEX_QUERY_ACCEPTANCE.md).
Dynamic mutation semantics are specified in [INDEX_DYNAMIC_CONTRACT.md](INDEX_DYNAMIC_CONTRACT.md), a normative amendment.
Initial P1 implementation: [typed cross-table queries](INDEX_CROSS_TABLE_QUERY.md).
No domain ontology, SQL or IQueryable dependencies. Preserve existing public APIs and file formats.

## 1. Identity and read consistency
- A table T has stable unique logical primary keys K(T); a physical offset is private and meaningful only in its table/revision.
- A read session S identifies a database generation plus a revision vector for all participating tables and index definitions. Every operator consumes and returns selections in S.
- Initial integration may use immutable published generations. Mutable tables must expose one committed batch revision and revision-validated read protocol, as specified in the dynamic contract. Reject stale sessions; do not promise MVCC.
- Do not retain locks across application callbacks, requests, or lazy public enumerators. Cross-table locking must have a fixed ordering; never acquire an arbitrary second lock inside a table callback.
- A selection is a set of distinct logical row identities in T, not a bag of index occurrences. Multiple matching index keys never multiply membership. The order is separate from membership.
- A prepared query binds all dependencies, comparator versions and normalized arguments. Disposal, mutation, incompatible index/schema revision or generation replacement invalidates it. Never silently refresh under the same token.

## 2. Logical algebra
Let U(T,S) be the live rows in T visible to the caller's supplied input selection (domain authorization is external).
- Equal(I,prefix), Range(I,prefix,lower,upper,includeLower,includeUpper), In(I,keys), Prefix(I,prefix,text) return sets of rows; compound bounds constrain the next component after the equality prefix. Open bounds are explicit. Empty IN and inverted bounds yield empty sets.
- Intersection A ∩ B, union A ∪ B, difference A − B require the same T and S. Complement is relative to an explicit U, never the entire database implicitly.
- ProjectKeys(A, field) returns distinct typed keys in a declared equality domain. It may use covering index entries, without decoding base rows.
- SemiJoin(A, a, B, b) = {x in A | exists y in B: a(x)=b(y)}. AntiJoin = A − SemiJoin. Null keys do not match by default. Duplicate right keys do not multiply left rows.
- Key equality and ordering have a declared stable codec/comparer; incompatible types/comparers fail explicitly, never stringify implicitly. Cross-table composition is by keys, not offsets.
- Multi-valued relationships are expressed as rows in a link/value table. A semi-join never silently chooses a value. Universal membership is expressed via anti-join / explicit containment of a specified key set.
- Exists over a conjunction on B uses the same B row for every conjunct. Separate semi-joins permit different witnesses. Query builders must preserve this distinction.
- Arbitrary residual predicates can run only on candidates; they execute before exact count, grouping and page. Explain marks the row/key decoding and full scan if required.

## 3. Ordering and grouping

Initial implementation: [prepared views](INDEX_PREPARED_VIEWS.md), including scalar/related grouping, explicit MIN/MAX reduction and stable logical-key ordering. Nested groups, numeric Sum and derived key transformations remain open.
A sort is an ordered list of (key selector, comparer identity, direction, missing policy, multi-value reduction). Single-valued table fields need no reduction. Derived keys may use joined key streams or caller-provided versioned projections.
- Compare lexicographically by sort components, then stable logical key ascending. Missing last is independent of ascending/descending. Reverse order must not reverse the missing partition or stable tie-breaker inadvertently.
- For multi-value order, the caller chooses MIN, MAX or a declared scalar; direction does not change the reduction. Reduction uses the declared comparator and only values in the supplied selection. No default cross-table reduction in the engine.
- A grouping key is scalar or a distinct set of keys per row. Group expansion is the set of (group key, row identity) pairs. One row can occur in multiple groups; duplicates of the same pair collapse. Missing is a separate typed key, not a magic display string.
- Group count = number of distinct selected rows in that group. Overall row count = |A|; occurrence count = sum of group counts. For nested groups, group identity is a tuple/path. Counts are computed before paging.
- Group order and row order are independent. GroupBy uses explicit key transformation (e.g., caller computes year); engine does not infer semantic bins. Support Count, distinct count, Min/Max first; Sum only for explicitly supported numeric types with overflow policy. Aggregates apply to selected rows/values, not unfiltered index entries.

## 4. Candidate public surface (names illustrative)
Keep IndexSelection<T>, TableIndex<T>, PreparedSelection<T>, PageWithTotal and Explain source compatible. Add interfaces/overloads incrementally.
```csharp
// Pseudocode; not available yet.
using var s = db.OpenReadSession(generation);
var a = s.Table<Association>().Index("source-type").Equal(sourceId, relationType);
var b = s.Table<Property>().Index("predicate-value")
    .RangePrefix(new[] { predicateId }, low, high);
var visible = s.Table<Property>().Index("origin").In(allowedOrigins);
var matched = a.SemiJoin(x => x.RelationId, b.Intersect(visible), y => y.ResourceId);
var plan = matched.OrderByIndex("source-type-date");
using var prepared = plan.Prepare(s);
var page = prepared.PageWithTotal(offset: 10000, limit: 40);
```
Return count, requested offset, actual bounded item count and snapshot identity. Offset >= count yields empty page, never rewinds; negative offset/limit rejected, zero limit defined as empty. Use long for counts and ranks; implementation may document smaller physical limits.
Group-aware prepared result returns distinct count, occurrence count, group counts and page of (group key, row identity). Materialize only page rows; keys and ranks may be prepared separately. Cursor continuation is optional, opaque, tied to plan and snapshot.

## 5. Physical index definitions
Logical definition is independent of implementation: table ID, index ID/name, key components and codecs, directions, equality/comparer version, null policy, key multiplicity, coverage predicate/version, stable tie-key and schema version.
- Base indexes: key+row reference or ordered reference plus key access; sorted scalar supports equality/range/order. No separate duplicate indexes merely for labels "filter" and "sort".
- Compound indexes support leftmost equality prefix and next-component bounds. A partial index is usable only when query proves its coverage. Non-leading predicates need another index or residual check.
- Multi-valued postings may repeat row references; count/dedup semantics remain logical. First implementation may use one physical value row per property occurrence.
- Text exact/prefix/range use explicitly declared normalized key or collation; substring requires a residual scan or n-gram candidates with exact verification. A locale sort key does not automatically support textual prefix or substring.
- Reopen must validate table generation, schema and index-definition fingerprint, row-reference range and complete build marker. An incompatible or damaged derived index is rebuilt or query fails clearly; never silently used.
- Persist immutable index files and manifest together in a staging generation, flush durable data/metadata, publish atomically using the existing generation mechanism. Prior generation remains readable until reader leases end. No partial publication across dependent tables.
- Mutable indexes must maintain logical static plus dynamic components; small changes must not force a full array merge at lookup. Reuse/generalize UIndex sparse rank correction after equivalence tests. Do not overwrite existing persistent formats or claim durability for current lazy RAM arrays.

## 6. Execution strategies and costs
Let N be index size, A/B candidate counts, D distinct join keys, M matched rows, H group occurrences, K page limit.
- Contiguous range: two binary searches O(log N), exact count from bounds, K row-reference reads O(K). Deep offset independent of offset depth, provided direct rank access exists.
- Same-table intersections: O(1) for same snapshot ranges; otherwise sorted merge O(A+B) or hash smaller side O(A+B) expected, with memory budget.
- SemiJoin: hash distinct right keys O(B+A) expected if both key streams available, or probe matching indexed keys O(D log N + matching postings); choose by sizes and coverage. No guarantee of sublinear arbitrary joins.
- General order: rank intersection with a matching order index, or sort matched key tuples O(M log M); grouping costs at least relevant memberships O(H) plus group ordering. Never build full-table rank maps repeatedly per page.
- Prepared ranks reuse exact counts and ordering; warm page O(K) references + K row decodes, excluding serialization and dependency lookups. No repeated enumeration/sort proportional to M for warm page.
- Explain reports chosen indexes, prefix/bounds, estimated/actual candidate counts, strategy, residual predicates, key/row decodes, bytes read, prepare vs page cost and cache/revision outcome. Counters must distinguish physical I/O from managed reads.
- Cancellation, bounded working memory and explicit resource-budget failure are required. External sort/spill is a later strategy, not a hidden unlimited allocation.

## 7. Index lifecycle and policy
Base indexes declared by application schema, hot compound indexes by explicit configuration. Arbitrary combinations use prepared selections with bounded lifetime/weight; do not create every permutation. Index registration, build, validation and eviction are separate from query semantics.
Automatic workload-driven index selection is research, not part of the correctness contract. Compare against the reference execution and retain explicit diagnostics.

## Computed and partial index implementation

See [computed and partial indexes](INDEX_COMPUTED_PARTIAL.md) for explicit versioned predicates and scalar key functions, checkpoint compatibility, prefix-plus-range queries and covering computed key projection. Automatic use of a partial index requires membership proof; current implementation requires explicit named selection.
