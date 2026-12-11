# Index workload catalog (Factograph-first)

Status: design evidence, not an implemented API or production telemetry.
Sources: Sergey303/Polar.Factograph main, inspected source paths below; Polar.DB
feature/ordered-uindex at d2137b1. Priorities are proposed, not measured frequencies.

## W1: RDF triples (same-table composition, P0)

Source: Storage/PolarDbTypedRdfReader.cs (FindCandidates, FindAsync);
Storage/PolarDbPhysicalRows.cs; Storage/PolarDbTypedSetFactory.cs.
Current physical fields: Subject, Predicate, ObjectKind, ObjectValue, SourceCassetteId,
SubjectPredicateKey, PredicateObjectKey. The last two are encoded synthetic strings.
Existing access paths: (subject,predicate), (predicate,kind,value), subject, predicate,
value, or All. Allowed cassette IDs and remaining terms are tested after Find.

| Query shape | Set operation / ordering | Existing behavior |
|---|---|---|
| Subject = s | exact | Find subject |
| Subject = s AND Predicate = p | intersection or compound prefix | synthetic key |
| Predicate = p AND Kind = k AND Value = v | intersection or compound equality | synthetic key |
| Kind = IRI AND Value = resource | intersection | Find value then filter |
| Any above AND Cassette IN allowed | intersection with union | post-filter |
| Predicate only, or Value only | exact, potentially huge result | materialize candidates |
| No bound terms | scan; restrict allowed cassettes | All |

Actual caller: Application/ProjectResourcePortraitService.cs reads outgoing and
incoming triples, sorts outgoing literals by predicate/language/value/TripleId,
direct links by predicate/value/TripleId, inverse links by predicate/subject/TripleId.
Paging inverse links is a proposed improvement, not currently an endpoint contract.
A triple is not a resource; do not merge rows by subject unless explicitly projecting
and deduplicating. Authorization is required before count, paging and enrichment.

## W2: class listing (P0, after W1)

Source: Application/OntologyClassSearchService.cs; Api/Endpoints/SearchEndpoints.cs
(/api/search/by-type); Application/ProjectResourceSummaryReader.cs.
Query: union descendant types (rdf:type triples), distinct subjects, visible live
resource heads, name selected from visible literals for requested language,
sort by display name (CurrentCultureIgnoreCase), then ResourceId; total + offset/limit.
Default limit 50; API caps at 100. Current implementation reads all summaries,
sorts and caches array per class/language/allowed-cassette set.
Not a simple index on triples: name and visibility are joined/derived. Experiment
with a narrow resource projection, but prove name-selection and authorization
equivalence; a global display name can expose hidden names or give wrong order.

## W3: collections (P1)

Application/ProjectCollectionMembershipReader.cs: inverse in-collection, followed
by collection-item lookup on membership subject; distinct membership references.
Application/ProjectCollectionItemEnricher.cs: read visible summaries, sort by
name/resource/membership, Take(limit). Preserve distinct membership identities;
a resource may occur more than once. Cross-table/path join and derived ordering.

## W4: exact name / alias variants (P1)

Storage/PolarDbSearchRows.cs; Storage/PolarDbTypedSearchReader.cs;
Application/ProjectNameSearchExecutor.cs.
NameSearch rows use precomputed SearchKey; multiple rows may refer to same literal.
Union hits for normalized variants, filter cassettes, group by resource,
calculate max score/rank, select language-sensitive display name, sort by rank
descending/name/id; enrich visible resources until limit.
Native prefix lookup is a candidate alternative to materialized prefix rows;
semantic equivalence must be checked. Top-K rank depends on query.

## W5: words (P1)

Application/ProjectWordSearchExecutor.cs: exact normalized word lookup per term,
cassette filter, group hits by resource, score, take limit*10 candidates, enrich names,
sort score/name/id then limit. OR/AND semantics must be explicit; existing heuristic
must not be silently changed into an exact global top-K.

## W6: potential duplicates (P1)

Application/ProjectPotentialDuplicateService.cs: exact literal predicate/value
plus optional name variants, deduplicate resource IDs, inspect type/ancestors and
visibility, sort alternative-writing/value/id and cap. Combines W1, W4 and W2.

## W7: temporal relation list (P2)

Application/SemanticRelationEntryCollector.cs: direct/inverse graph edges,
complex relation members, deduplicate relation IDs; date from relation or document
member, missing dates last, date/group/title/key order.
Requires derived projection or joins; range/date ordering and paging are future
requirements, not existing endpoint parameters.

## W8: general library acceptance workloads (hypothetical)

- Catalog products: category IN, price range, in-stock, price/id order, count/page.
- Event log: service/severity equality, time range, newest first; append-heavy.
- Local archive: owner/cassette filters, name prefix, modified date order.
These are independent of RDF and keep the API generic.

## Reproducible experiment design

Use W1 as first real schema. Compare scan, smallest candidate + membership,
intersection of independent indexes, ordered scan with membership, compound prefix.
For W2 use existing application result as oracle, only then try projection.
Vary N=10^4,10^5,10^6; rare/common values, skew and correlation, D=0/10/1000
changed keys, offsets 0/mid/deep, K=20/50/100, single/multiple cassette IDs.
Measure candidate IDs, decoded full rows, bytes read (index/base separately),
cold/warm time, memory, build/update/reopen cost and persistent bytes.
Check exact ordered rows, total, duplicate/tombstone handling, rights, reopen.
Do not infer real distribution or frequency from source. Collect anonymized query
shape counts, cardinality histograms and timing on representative data before
choosing permanent compound indexes or automatic planner thresholds.

Source base: https://github.com/Sergey303/Polar.Factograph/tree/main/src
