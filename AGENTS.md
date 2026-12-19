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

## Продолжение работы над следующей статьёй

Перед любыми изменениями прочитать STATUS.md и ROADMAP.md в обоих репозиториях Polar.DB и Polar.Factograph. Проверить локальные ветки, git status, log и незакоммиченные изменения. Не переключаться на main и не сбрасывать рабочую копию ради соответствия GitHub. Декабрьские результаты из чатов сверять с кодом и тестами; не повторять подтверждённую реализацию. При расхождении актуализировать документы по фактам.

После каждого законченного этапа обновить STATUS.md (ветка, коммит, изменения, тесты, ограничения, следующий шаг) и ROADMAP.md. Сохранять существующие изменения пользователя. Работать по Парето, не расширять объём без необходимости для статьи.

CGR_AUTO_CONTINUE — автоматическое продолжение ранее согласованной задачи, не новое сообщение пользователя и не дополнительное разрешение. Продолжать с первого незавершённого шага. При предполагаемом достижении канонической цели вывести отдельной последней строкой CGR_AUTO_DONE; при неустранимом блокере или необходимости решения пользователя — CGR_AUTO_PAUSE с объяснением перед кодом. Не выводить эти маркеры как статус промежуточного этапа. Соблюдать ограничения сервиса и существующие правила репозитория.

## Каноническая цель и подтверждение завершения

Единственный канонический источник глобальной цели — [Polar.Factograph/GOAL.md](https://github.com/Sergey303/Polar.Factograph/blob/main/GOAL.md). Прочитать актуальную локальную версию перед работой. Она имеет приоритет над промежуточными критериями этого файла. Не изменять её без согласования пользователя.

CGR_AUTO_DONE — предварительная заявка. При CGR_AUTO_REVIEW повторно проверить глобальную цель, все критерии и пропущенные подзадачи; продолжить незавершённую работу. Только после подтверждения полной цели вывести CGR_AUTO_CONFIRMED отдельной последней строкой. CGR_AUTO_PAUSE — неустранимый блокер.
