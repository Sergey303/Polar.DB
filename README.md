# Polar.DB

Polar.DB is a .NET library for schema-defined structured data and append-oriented persistent sequences. It is designed for practical storage and retrieval flows where records are represented as Polar values and written to binary streams.

The current main-branch library provides low-level and high-level access patterns. You can work directly in an object-like style (`object[]` values aligned with `PTypeRecord` fields), use `RecordAccessor` for named field access over the same record layout, or use the separate `Polar.DB.Typed` assembly for record-based `DbSet<T>` storage.

The repository also includes index/search samples around the current public APIs (`USequence`, `SVectorIndex`, `UVectorIndex`, `UVecIndex`, `UIndex`) and tests that protect documented behavior.

## Supported Frameworks

- `netstandard2.0`
- `netstandard2.1`
- `netstandard3.1`
- `net5.0`
- `net6.0`
- `net7.0`
- `net8.0`
- `net9.0`
- `net10.0`

`Polar.DB.Typed` currently targets `net10.0`.

## Quick Start

Both low-level examples below use the same schema and produce the same logical result (`id=1, name=Alice, age=30`).

Object-like quick start
```csharp
using Polar.DB;

var personType = new PTypeRecord(
    new NamedType("id", new PType(PTypeEnumeration.integer)),
    new NamedType("name", new PType(PTypeEnumeration.sstring)),
    new NamedType("age", new PType(PTypeEnumeration.integer)));

using var stream = new MemoryStream();
var sequence = new UniversalSequenceBase(personType, stream);
sequence.Clear();
sequence.AppendElement(new object[] { 1, "Alice", 30 });
sequence.Flush();

var person = (object[])sequence.GetElement(8L);
Console.WriteLine($"{person[0]} {person[1]} {person[2]}");
``` 

RecordAccessor-like quick start
```csharp
using Polar.DB;

var personType = new PTypeRecord(
    new NamedType("id", new PType(PTypeEnumeration.integer)),
    new NamedType("name", new PType(PTypeEnumeration.sstring)),
    new NamedType("age", new PType(PTypeEnumeration.integer)));

var accessor = new RecordAccessor(personType);
using var stream = new MemoryStream();
var sequence = new UniversalSequenceBase(personType, stream);
sequence.Clear();
sequence.AppendElement(accessor.CreateRecord(1, "Alice", 30));
sequence.Flush();

var person = (object[])sequence.GetElement(8L);
Console.WriteLine($"{accessor.Get<int>(person, "id")} {accessor.Get<string>(person, "name")} {accessor.Get<int>(person, "age")}");
```

## Typed DbSet

The `Polar.DB.Typed` package provides append-oriented typed tables with one primary key and optional lazily built external-key indexes.

```bash
dotnet add package Polar.DB.Typed --version 2.1.3
```

```csharp
using Polar.DB.Typed;

public sealed record Person(int Id, string Name, string City);

using var people = new DbSet<Person>("data", options => options
    .Name("people")
    .UseKey(person => person.Id)
    .UseExternalKey(person => person.City));

people.Append(new Person(1, "Alice", "Novosibirsk"));
people.Append(new Person(2, "Bob", "Riga"));

Person alice = people.GetByKey(1);
IReadOnlyList<Person> inRiga = people.Find(person => person.City, "Riga");
```

The current automatic typed schema supports constructor/property fields of these CLR types:

- `int`;
- `long`;
- `Guid`;
- `string`;
- `bool`.

New `Guid` fields use the native fixed-size 16-byte Polar `guid` type. Tables created by earlier
versions with string-backed `Guid` fields remain readable in their legacy storage mode; their
`schema.json` metadata is upgraded without rewriting the table data.

Tables containing a CLR `Guid` also record a `guid-layout.v1` fingerprint beside
`schema.json`. On reopen it must match the declared field layout. Early native and
legacy tables without this marker are checked once before the marker is created;
variable-size records are scanned and checked for serialization compatibility.
The marker never rewrites existing data. Keep `schema.json`, `guid-layout.v1`, and
the data files together when copying or restoring a table. Removing the marker
from a large older table causes another full validation scan on next open.

Primary and external key fields must implement both `IComparable` and `IComparable<T>`.

## Canonical Scenarios

- Defining schemas with `PType`, `PTypeRecord`, `PTypeSequence`, and `NamedType`.
- Writing records/data through append-oriented flows (`AppendElement`, `Flush`, `Load`, `Build` where applicable).
- Reading records/data through sequence scans (`ElementValues`, `GetElement`, `GetByKey`, index lookups).
- Named access through `RecordAccessor` for field-by-name get/set and shape validation.
- Using object-like (`object[]`) record values as the lower-level baseline representation.
- Using `DbSet<T>` for typed append, primary-key lookup, complete scans, and external-key lookup.
- Building and using indexes with currently supported APIs (`SVectorIndex`, `UVectorIndex`, `UVecIndex`, `UIndex`) in `USequence` scenarios.

## Ordered index traversal

A non-hashed `UIndex` can enumerate current applicable records in comparer order.
Configure it before loading/building the sequence (or before refreshing an existing
sequence), using the same index storage and configuration on reopen.

```csharp
using Polar.Universal;

// For an existing USequence of object[] records with a configured primary key:
var byName = new UIndex(streamGen, sequence,
    applicable: _ => true,
    hashFunc: null,
    comp: Comparer<object>.Create((a, b) =>
        StringComparer.Ordinal.Compare((string)((object[])a)[1],
                                       (string)((object[])b)[1])));
sequence.uindexes = new IUIndex[] { byName };
sequence.Build();

foreach (var row in byName.GetAllOrdered())
    Console.WriteLine(((object[])row)[1]);

// Equivalent: sequence.GetAllOrdered(0).
```

The persistent index contains sorted Int64 record offsets. Traversal lazily merges
the persisted order with the dynamic tail and excludes superseded or deleted
records. Only the dynamic part may need sorting before traversal. Equal keys in
newly built snapshots are ordered by ascending physical offset; rebuild older
snapshots if that tie order is required. Do not mutate the sequence or index while
enumerating. Hash-based indexes do not provide global comparer order.

## Paging

All paging methods accept a zero-based `long start` and a non-negative
`long count`. They return lazy enumerations of at most `count` rows.
A start beyond the end or a zero count returns an empty enumeration;
negative arguments throw. The range is truncated at the end.

```csharp
var physical = physicalSequence.GetPage(100, 20); // UniversalSequenceBase
var current = sequence.GetPage(100, 20);          // USequence, physical order
var ordered = byName.GetPage(100, 20);             // UIndex, comparer order
var same = sequence.GetOrderedPage(0, 100, 20);    // equivalent
```

- Physical fixed-size paging seeks directly to the first record; variable-size
  paging must skip the prefix because ordinal-to-offset mapping is not stored.
- Logical paging counts only current, non-empty records; it scans the physical
  sequence until the requested logical rank.
- Ordered paging counts current, applicable records. After a successful build
  or a complete, unchanged checkpoint refresh, all static index positions
  are logical ranks. A deep page reads only the requested offsets and rows.
  Every append (including a non-applicable replacement) invalidates the cached
  ranks. For a known snapshot with append-only changes, the next page lazily
  builds an in-memory sparse rank correction from the primary-key dictionary:
  locate the superseded static rows, locate insertion boundaries for current
  dynamic rows, and store only nonempty static ranges and inserted offsets.
  Later pages binary-search the cumulative range ends and read only the
  requested rows; no prefix traversal or complete index rebuild is required.
  The plan is invalidated by the next append, clear, refresh or build.
  If the baseline is unknown or a correction refers to an existing physical
  offset, the implementation falls back to the previous merge-and-skip path.
- No file-format change or extra persistent paging index is needed. Index
  definitions and storage must remain consistent across reopen. Do not mutate
  data during enumeration or between pages if a consistent multi-page view
  is required. The library does not provide snapshot isolation here.

For a static index of N rows, D distinct changed primary keys since its
checkpoint, and a page of K rows, the sparse plan takes O(D) additional entries
and typically O(D log N + D log D) preparation work, plus primary-key lookup,
hash collisions and record decoding. Old snapshots may have unsorted physical
offsets within equal-key groups; locating an exact removed row can require a
linear scan of such a group. Once cached, a page takes O(log(D + 1) + K)
range/offset operations, irrespective of page depth. Dynamic-row payloads are
not retained by the correction plan. The unsorted logical sequence still
uses its original prefix scan.

## Typed index composition and research

- [Factograph-first query workload catalog](docs/INDEX_WORKLOAD_CATALOG.md)
- [Typed index composition API and design](docs/INDEX_COMPOSITION_API_DESIGN.md)
- [Indexed photo gallery example](docs/INDEX_GALLERY_EXAMPLE.md)

Named query indexes support composition, compound prefixes, ordering and paging.
The initial implementation uses derived in-memory indexes rebuilt on reopen.
The workload catalog preserves future research separately.

## Storage Model Constraints

- The logical end of valid data is the primary boundary, not incidental `Stream.Position` cursor movement.
- `AppendOffset` is treated as the logical end-of-valid-data marker for append operations.
- Physical stream length is not automatically the authoritative logical end in all cases (especially during recovery/normalization paths).
- Recovery/refresh normalize state from readable data and logical boundaries before continuing writes.
- Data must be stabilized (written and normalized) before indexes/state are treated as finalized.

Overwrite Safety

- Do not assume arbitrary variable-size in-place overwrite is safe by default.
- Prefer documented append-oriented and canonical scenarios.
- Only rely on overwrite behaviors that are explicitly demonstrated by current tests/samples.
- A narrow supported overwrite case exists for fixed-size records written at known valid offsets.

## Build and Test

```bash
dotnet build Polar.DB.slnx
dotnet test tests/Polar.DB.Tests/Polar.DB.Tests.csproj
```

To produce both NuGet packages:

```bash
dotnet pack Polar.DB.slnx --configuration Release
```

## Naming

- Canonical public name: `Polar.DB`.
- Typed package name: `Polar.DB.Typed`.
- Legacy `PolarDB` naming may appear only in preserved historical/external references.
