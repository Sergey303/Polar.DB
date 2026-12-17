# P3 increment: prepared ordering, grouping and aggregates

Implemented generic typed view operations on the selected live rows. See [query contract](INDEX_QUERY_CONTRACT.md), [cross-table selection](INDEX_CROSS_TABLE_QUERY.md), and [dynamic contract](INDEX_DYNAMIC_CONTRACT.md).

## API

```csharp
var allowedValues = properties.Index("visible").Equal(1);
var selection = links.Index("source").Equal(rootId);
var view = selection.View()
    .OrderByRelated(x => x.TargetId, allowedValues, v => v.ResourceId,
        v => v.Year, RelatedReduction.Min, descending: true)
    .OrderBy(x => x.RelationDate, descending: false);
var ordered = view.Prepare();
var page = ordered.Page(10_000, 40);

var groups = view.GroupByRelated(x => x.TargetId, allowedValues,
    v => v.ResourceId, v => v.Year);
var unique = groups.DistinctCount;
var occurrences = groups.OccurrenceCount;
var catalog = groups.Groups();
var yearPage = groups.Page(GroupKey<int>.Present(1985), 0, 40);
var acrossGroups = groups.Page(10_000, 40);
var stats = selection.Aggregate(x => x.RelationDate);
```

The example uses application-defined tables and typed fields. View() carries the source membership and all dependency tables; it replaces the earlier index ordering with its own explicit order. OrderBy calls append lexicographic keys, up to eight. Without sort keys the order is primary logical key ascending. Selectors must be direct CLR schema fields, not arbitrary callbacks. Ordinal string comparisons, native comparable key domains, missing always last in either direction. Equal keys are resolved by stable primary logical key ascending, not physical offset. Existing IndexSelection ordering API and legacy offset ties remain unchanged.

Related ordering uses an explicit MIN or MAX of the supplied right-side selection's distinct non-null values for each matching join key. Descending does not change the chosen reduction. Related groups include one occurrence per distinct matching value; no matches -> typed missing group. Missing is not a sentinel string or zero. Groups have their own independent ascending/descending order and preserve the view row order internally. Exact distinct and occurrence counts are separate. Page can select a group or cross group boundaries; offsets past end return empty. Aggregate reports total row count, non-null value count, distinct value count, HasValues, Min and Max (ignore Min/Max when HasValues is false). Numeric Sum, derived temporal buckets and nested group paths are not implemented yet.

## Execution and costs

Prepare obtains the entire dependency gate set in canonical order, including nested right-side joins. Read the selected offsets and keys, preferably from a covering index; fallback reads raw records without hydrating objects. Related keys are joined through typed values, never cross-table offsets. Shared distinct right-side value arrays and reduced MIN/MAX values are reused per join key within one preparation. The current related operation scans the supplied right selection once; it does not yet implement sparse right-side seek planning. A covering index containing both join and value fields avoids decoding right records. Right-side filtering is explicit; application must provide the already authorized selection before grouping or reduction. No ACL is inferred by this library.

Arbitrary order materializes matched offsets and key maps and sorts O(M log M), with O(M * number of sort keys) auxiliary maps plus right-side value maps. Group expansion is O(H) for H distinct memberships, then group-key sort. Prepared group prefix ranks permit global page seek O(log G + K), per-group seek expected O(1) + O(K); the ordinary prepared ordered page is O(K). Only requested rows are hydrated on page access. Counts are already computed. No repeat of joins/sort/grouping during warm paging. Preparation is not persisted or incrementally patched; mutation of any dependency invalidates all access to the prepared result, including catalog and counts. No cross-request snapshot lease or MVCC.

Default per-selection bound 1,000,000 rows, 20,000,000 logical work units (key visits/reductions/group occurrences), configurable and cancellable. These are preparation guards, not strict byte-memory or end-to-end time bounds: underlying selection evaluation, lazy index build, CLR key sizes and sorting may consume additional resources; cancellation checked before/after sorting and during key/group traversal. The limits do not cover all operators in the existing query engine. External sort/spill, diagnostics for actual reads, and optimizer planning remain future work.

## Verification

TypedGroupedViewTests exercises distinct group membership, typed missing versus zero, hidden-right values excluded through caller filtering, ascending and descending groups, cross-group paging, min/max independent of direction, lexicographic order, stable logical tie after replacement, revision invalidation, counts and aggregate extrema, budgets and cancellation. TypedGroupedViewScaleTests checks 100,000 selected relations / 150,000 group occurrences against reference order, deep and repeated pages, and nested right dependency invalidation. No assertion of physical I/O measurements, persisted arbitrary orders, or Factograph integration.

For explicit scalar-only external grouping see [disk-backed scalar groups](INDEX_DISK_GROUPS.md).
