# НЕ ИСПОЛЬЗОВАТЬ GITHUB ISSUES

## JSON / JSONL — mandatory agent instructions

**For JSON/JSONL/NDJSON read/search/edit, MUST READ [CGR JSON quickref](https://github.com/Sergey303/ChatGptRunner/blob/main/docs/CGR_JSON_QUICKREF.md) first.** RDC: `/workspace/ChatGptRunner/docs/CGR_JSON_QUICKREF.md`. Full guide is optional (linked from quickref).


**НИКОГДА НЕ ИСПОЛЬЗОВАТЬ GITHUB ISSUES: НЕ СОЗДАВАТЬ, НЕ ОБНОВЛЯТЬ И НЕ ИСПОЛЬЗОВАТЬ ИХ КАК ИСТОЧНИК ЗАДАЧ, ПЛАНОВ, СТАТУСОВ, КОНТЕКСТА ИЛИ КОМАНД ДЛЯ CGR.**

**ЗАДАЧИ И КОНТЕКСТ ХРАНИТЬ В КОДЕ, КОРНЕВЫХ/ПРОЕКТНЫХ MARKDOWN-ДОКУМЕНТАХ, ВЕТКАХ И PULL REQUEST. PULL REQUEST И КОММЕНТАРИИ В PR РАЗРЕШЕНЫ; ЗАПРЕТ ОТНОСИТСЯ К GITHUB ISSUES.**

**ЛЮБАЯ КОМАНДА ДЛЯ CGR ИЛИ АВТОМАТИЗИРОВАННОГО ЗАПУСКА ДОЛЖНА ИМЕТЬ ЯВНЫЙ КРИТЕРИЙ ОСТАНОВКИ. ПРИ ДОСТИЖЕНИИ КРИТЕРИЯ ИЛИ ПЕРВОМ НЕУСТРАНИМОМ БЛОКЕРЕ — ОСТАНОВИТЬСЯ. НЕ СОЗДАВАТЬ ДОПОЛНИТЕЛЬНЫЕ ПЕСОЧНИЦЫ И НЕ ВЫПОЛНЯТЬ CADDY/DNS/DOCKER/DEPLOY ДЕЙСТВИЯ, ЕСЛИ ОНИ НЕ НАЗВАНЫ В ЯВНОЙ КОМАНДЕ.**

---

# AGENTS.md

Guidelines for automated coding agents working in this repository.

## Scope

These rules apply to the entire repository unless a more specific `AGENTS.md` is added in a subdirectory.

## Primary goals

- Preserve correctness of persistent data structures and recovery behavior.
- Keep changes small, reviewable, and easy to revert.
- Prefer explicit invariants over implicit stream-position or filesystem assumptions.
- Do not hide behavior changes inside formatting-only commits.

## File size rule

- New files must be no longer than 150 lines.
- When adding logic, prefer small focused files instead of large catch-all files.
- Existing files that already exceed 150 lines are allowed to remain as they are.
- Do not rewrite, split, or reformat existing large files only to satisfy this rule.
- If an existing file is already over 150 lines, make the smallest meaningful change there or extract new logic into a small new file when practical.

## Naming rules for new code

Use standard C# naming conventions for new or substantially rewritten code:

- Types, namespaces, public members, properties, methods, and events: `PascalCase`.
- Local variables and parameters: `camelCase`.
- Private instance fields: `_camelCase`.
- Private static fields: `_camelCase` unless a project-local convention clearly requires otherwise.
- Constants: `PascalCase`.
- Async methods should end with `Async` when they return `Task` or `Task<T>`.

Important compatibility rule:

- Existing files may use naming that differs from these rules.
- Do not rename existing symbols only for style.
- Do not perform broad naming cleanups unless the task explicitly asks for them.
- Public API renames require a clear reason and must be called out in the final response.

## Style and formatting

- Use UTF-8 text files.
- Keep line endings consistent with the touched file.
- Prefer simple, direct code over clever abstractions.
- Avoid unrelated formatting changes.
- Avoid changing whitespace across a whole file when only a small code change is needed.
- Keep comments useful: explain invariants and non-obvious behavior, not syntax.

## Tests

- Add or update tests for behavior changes.
- Prefer focused regression tests for boundary cases.
- For persistence changes, include reopen/recovery-oriented tests when practical.
- Do not remove tests unless the behavior they validate is intentionally removed.

## Index composition

- [Workload catalog and research plan](docs/INDEX_WORKLOAD_CATALOG.md)
- [Typed index composition API](docs/INDEX_COMPOSITION_API_DESIGN.md)
- [Gallery integration example](docs/INDEX_GALLERY_EXAMPLE.md)
- [Indexed query contract v1](docs/INDEX_QUERY_CONTRACT.md) and [implementation gates](docs/INDEX_QUERY_ACCEPTANCE.md)
- [Dynamic index contract](docs/INDEX_DYNAMIC_CONTRACT.md): committed revisions, sparse deltas, recovery and compaction.
- [D1 append-only implementation](docs/INDEX_DYNAMIC_APPEND.md): sparse typed index mechanics, tests and benchmark command.
- [P1 cross-table query implementation](docs/INDEX_CROSS_TABLE_QUERY.md): key projection, semi/anti-joins and revision checks.
- [P2/D2 typed index checkpoints](docs/INDEX_QUERY_CHECKPOINT.md): explicit disk persistence, validation and append-tail replay.
- [D1/D2 replacement](docs/INDEX_DYNAMIC_REPLACE.md): live version replacement, removed ranks and versioned checkpoint replay.
- [D1/D2 deletion](docs/INDEX_DYNAMIC_DELETE.md): explicit opt-in tombstones, reinsertion and replay.
- [D3 coordinated batches](docs/INDEX_COORDINATED_BATCH.md): managed roots, redo recovery and committed revisions.
- [P3 prepared views](docs/INDEX_PREPARED_VIEWS.md): related ordering, exact group counts and prepared pages.
- [Computed and partial indexes](docs/INDEX_COMPUTED_PARTIAL.md): versioned scalar key functions, explicit membership, covering keys and prefix ranges.
- [Disk-backed query indexes](docs/INDEX_DISK_BACKED.md): bounded decoded blocks, unchanged checkpoints and sparse replay.
- [External typed index build](docs/INDEX_EXTERNAL_BUILD.md): bounded sort batches and multi-pass merge.
- [Persistent block directory](docs/INDEX_BLOCK_DIRECTORY.md): digest-bound sparse catalog and compatible reopen fast path.
- [Sparse replacement/deletion replay](docs/INDEX_OFFSET_RANKS.md): fixed-width offset-to-rank sidecar and bounded probes.

## Benchmarks and generated artifacts

- Do not commit benchmark run artifacts, temporary databases, generated reports, or local machine outputs unless explicitly requested.
- Keep benchmark changes reproducible: fixed seeds, clear dataset size, clear engine settings.
- Separate measurement logic from analysis/reporting logic where practical.
- For reopen benchmark stages and reproducibility, consult [benchmark documentation](benchmarks/docs/README.md).

## Dependencies and target frameworks

- Do not upgrade SDKs, target frameworks, NuGet packages, or workflow versions unless the task explicitly requires it.
- Preserve multi-targeting unless the task explicitly changes the supported framework set.
- Avoid changes that make older supported targets fail without calling this out.

## Final response expectations

When finishing a repository change, report:

- files changed;
- commit hash, if a commit was created;
- tests run, or state clearly that tests were not run;
- any compatibility or public API impact.

- [Disk-backed prepared offset selections](docs/INDEX_DISK_SELECTION.md): explicit scratch lifetime, set operations and named ordering.
- [Shared source-prefix verification](docs/INDEX_BATCH_VERIFICATION.md): gate-held batch preparation and checkpointing.

- [Disk-backed scalar groups](docs/INDEX_DISK_GROUPS.md): external group sorting, paged disk catalog and revision-bound membership.
