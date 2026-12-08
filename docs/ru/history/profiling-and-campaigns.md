# Профилирование и предметные кампании

> **Язык /
Language:** [Русский](profiling-and-campaigns.md) · [English](../../en/history/profiling-and-campaigns.md) · [Documentation index](../../README.md)

## Profile run

`profile run` формирует workflow для build, отдельных неинструментированных timing passes и captures. Для нескольких
вариантов задаются повторяемые
`--variant NAME=BUILD_DIR`; имя начинается с lowercase буквы и содержит lowercase буквы, цифры и `_`. Нужны различные
имена и build directories.

```sh
CMakeWorkflow profile run --variant normal=out/normal --variant lto=out/lto --target bench --config Release --repeats 10 --backend auto --mode diagnostic --results-dir out/profiles -- --case chain-4
```

`bench` и его `--case` здесь — пример контракта пользовательской программы; такая target должна действительно
существовать в обоих настроенных деревьях. CLI не включает O3/LTO по названию варианта. Compiler flags определяет
проект.

Основные options: `--build-dir` либо `--variant`, `--target`, `--config`,
`--backend`, `--mode`, `--repeats` (1–100), `--timeout-seconds` (0 < N ≤ 86400),
`--results-dir`. Аргументы executable идут после `--`.
`--source-dir` и `--preset` позволяют задать явный configure одного дерева;
`--preset` с несколькими вариантами отклоняется как неоднозначный.

Также реализован shortcut `--campaign main-o3-lto` с `--o3-build-dir` и
`--lto-build-dir`; его target по умолчанию — `dagflow_stress_bench`. Для общего API удобнее явно задавать варианты и
target.

Timing samples отделены от инструментированных captures. Порядок вариантов чередуется между повторениями. `diagnostic` —
recipe отдельных CPU и scheduler captures, а не новый универсальный режим платформенного profiler. На Linux profile run
дополнительно планирует counters-pass для perf, когда выбран режим, отличный от `counters`.

## Backend и возможности

Источник — [ProfileWorkflowExecutor](../../../src/CMakeWorkflow.Profiling/Workflows/ProfileWorkflowExecutor.cs)
и [Backends](../../../src/CMakeWorkflow.Profiling/Backends).

| Хост    | Backend       | Режимы backend                    |
|---------|---------------|-----------------------------------|
| Linux   | `perf`        | `cpu`, `scheduler`, `counters`    |
| Windows | `etw`         | `cpu`, `scheduler`                |
| macOS   | `instruments` | `cpu`, `scheduler`, `allocations` |

`auto` выбирает backend текущего хоста. **Набор modes у backend не равен набору modes высокоуровневого `profile run`:**
его parser сейчас принимает
`cpu`, `scheduler`, `counters`, `diagnostic`. Например, наличие allocations у Instruments не означает поддержку
`profile run --mode allocations`. На workflow profile-узле mode передаётся через `options` и проверяется backend.

Наличие perf/WPR/xctrace не гарантирует нужных прав и kernel events. Успешный `perf stat` не доказывает доступность
`perf record` или scheduler tracing. Ошибки captures должны оставаться ошибками даже после успешного импорта результата
в History. Метрики разных backend нельзя считать эквивалентными.

## Analyze и артефакты

```sh
CMakeWorkflow profile analyze RUN_DIRECTORY
```

Analyze обрабатывает сохранённые captures; он не запускает benchmark заново. В зависимости от результата создаются
`analysis.json`, timing
`comparison.json`, `counter-comparison.json`, нормализованные stack/scheduler данные и дополнительные отчёты. Исходные
traces и manifests остаются артефактами. Источник точных
outputs — [ProfileCommand.cs](../../../src/CMakeWorkflow.Profiling/ProfileCommand.cs).

Эти profile-команды не имеют общего JSON completion protocol. При успешном анализе CLI печатает
`Profile analysis: PATH_TO_ANALYSIS_JSON`, при replay —
`Profile replay: RUN_DIRECTORY`. Интеграция должна проверять exit code и эти реальные пути, а не выбирать «самую свежую»
папку сканированием.

## Replay сохранённой пары

В текущем рабочем дереве реализован
[ProfileReplayCommand](../../../src/CMakeWorkflow.Profiling/Replay/ProfileReplayCommand.cs):

```sh
CMakeWorkflow profile replay BASELINE_DIRECTORY CANDIDATE_DIRECTORY --node RUN_NODE --backend auto --timeout-seconds 300 --results-dir out/profiles
CMakeWorkflow profile replay BASELINE_DIRECTORY CANDIDATE_DIRECTORY --node api-workloads --case chain-4 --harness 0 --backend auto --results-dir out/profiles
```

Для direct run используется проверенная executable identity из сохранённого отчёта. Для invoke нужен конкретный harness
case с native replay descriptor и snapshot бинарника. Команда проверяет hash, argv, workload recipe и affinity; один и
тот же mutable executable path у baseline/candidate отклоняется. Окружение, которое нельзя воспроизвести из сохранённых
данных, также может сделать replay недопустимым.

Replay выполняет инструментированные проходы исходной нагрузки. Это не новые неинструментированные timing samples.
Наличие пары в History или общего имени case не является доказательством replayability. Возможность относится к
локальным доработкам исходников; проверяйте наличие команды в используемом CLI.

## DagFlow harness

Invoke-узел может явно задать `harnessDirectory` относительно build tree. Native target должен сам писать туда
`manifest.json`, `summary.json`,
`runs.jsonl`. До запуска каталог должен отсутствовать либо быть пустым. Фиксированный каталог с предыдущими результатами
не допускается для такого ingestion: иначе нельзя установить принадлежность данных текущему run.

После успешного invoke CLI сохраняет копии под run-каталогом и записывает ссылки в outputs/events. Поддерживаются
snapshot и native replay metadata в соответствии с
[DagFlowHarnessSnapshot.cs](../../../src/CMakeWorkflow.CMake/Artifacts/DagFlowHarnessSnapshot.cs). Плагин не должен самостоятельно искать
подходящий harness в build tree.

History импортирует успешные non-warmup samples с методом `dagflow-harness`, проверяя структуру, идентичность и
необходимые hashes/counts. Raw output числа сохраняют свои units: summary fixed-point `scale` не является масштабом raw
measurements. Instrumented diagnostic builds не следует использовать как timing baseline без проверки сопоставимости.

## Остальные кампании

Реализация: [CampaignCommand.cs](../../../src/CMakeWorkflow.Campaigns/CampaignCommand.cs). Эти команды предметно связаны с
DagFlow; обычному CMake-проекту они не нужны.

| Команда                   | Основные параметры                                                                                                                      |
|---------------------------|-----------------------------------------------------------------------------------------------------------------------------------------|
| `dagflow mutation run`    | `--source-dir`, `--suite`, `--cxx`, `--seed`, `--cases`, `--steps`, `--timeout`, `--report`                                             |
| `dagflow weak-memory run` | `--source-dir`, `--protocol`, `--relacy`, `--cxx`, `--timeout`, `--report`, optional `--mutant` (baseline plus one named mutant)        |
| `dagflow fuzz seed`       | `--layer`, `--source-dir`, `--output`                                                                                                   |
| `dagflow fuzz run`        | `--build-dir`, `--layer`, `--backend`, `--config`, `--duration`, `--timeout`, `--max-len`, `--corpus`, `--results-dir`, `--replay-only` |
| `dagflow fuzz triage`     | `--run-dir`                                                                                                                             |
| `dagflow fuzz merge`      | `--run-dir`, `--output`, `--coverage`                                                                                                   |

Fuzz backend должен совпадать с конфигурацией дерева:
`libfuzzer`, `aflpp`, `honggfuzz`. Fuzz run ограничивает duration 1–86400 секунд, input timeout 1–3600 секунд и max
length 1–1048576 байт. Coverage merge может запускать fuzzer; это не просто копирование файлов. Merge принимает успешный
сохранённый run и проверяет snapshot corpus.

Mutation/weak-memory сохраняют report и `campaign-completion.json`, используемый для проверки завершённости и импорта.
Fuzz run печатает свой фактический
`Fuzz run: ...`; triage создаёт `triage.json`, merge — `merge.json`. Не считайте незавершённый report успешным и не
обещайте rollback corpus или созданных файлов при отмене.

## Качество анализа и perf counters

Рецепт профилирования исполняется обычным workflow engine:

```sh
CMakeWorkflow workflow generate profile --build-dir out/build/release --target bench \
  --config Release --repeats 3 --backend perf --mode cpu \
  --output workflows/profile.json -- --case chain
CMakeWorkflow workflow plan workflows/profile.json
CMakeWorkflow workflow run workflows/profile.json --results-dir out/profile-results
CMakeWorkflow profile analyze RUN_DIRECTORY
```

На Linux timing без инструментирования отделён от PMU-счётчиков `perf stat` и выборок стеков `perf record`. CPU capture
запрашивает `cycles:u` и пользовательские call chains; он не меняет `perf_event_paranoid` и не требует kernel call
chains. Для scheduler tracepoints нужны отдельные разрешения. Суффиксы `:u` и `:k` обозначают разные домены событий.
Исходные имена сохраняются. IPC (`instructions / cycles`), cache MPKI (`1000 * cache-misses / instructions`) и branch
MPKI (`1000 * branch-misses / instructions`) вычисляются только для совместимого домена. При multiplexing perf
возвращает масштабированную оценку; отчёт сохраняет процент времени работы счётчика. Недоступное событие не считается
нулём. Автоматической эквивалентности с ETW или Instruments нет.

`traces/normalized/*.stacks.json` версии 2 содержит стеки в порядке от корня к листу, число выборок и
разрешённых/неразрешённых кадров, статус `complete`, `partial` либо `no_samples`. `symbolizedSamples` означает хотя бы
один разрешённый кадр, `fullyResolvedSamples` — все сохранённые кадры. `selfSamples` у горячей функции — число выборок с
этой функцией в листе, не CPU-время и не inclusive overhead. Для улучшения символизации нужны debug symbols.
`analysis.json` отдельно показывает `captureStatus` и `analysisStatus`, краткую сводку и ошибки декодирования. Если
`perf script` выводит данные без распознаваемых заголовков samples, анализ возвращает ненулевой код, сохраняя исходный
trace. Повторный анализ проверяет hash trace и атомарно обновляет аналитические результаты без новой сборки или запуска
benchmark. Малое число выборок не даёт статистического заключения о регрессии.

В схеме стеков v2 `samples` — число распознанных заголовков выборок, а `parsedSamples` — число выборок хотя бы с одним
кадром. Анализатор сохраняет до 96 кадров на выборку и сообщает о сокращении стека. `droppedDistinctStacks` является
нижней оценкой, если достигнут лимит различных стеков.

В Windows режим `cpu` использует профиль WPR `CPU` с записью стеков выборок. Публикация CLI для Windows включает
каталог `etw-stack-reader`. Он должен находиться рядом с CLI, чтобы `dagflow profile analyze` сопоставлял выборки со стеками
из ETL через TraceEvent. Источник CPU-выборок указан в `cpuSampleSource`, события планировщика по-прежнему читает
`tracerpt`. Адреса кадров учитываются в `parsedSamples` и остаются без символов. Для старых записей `CPU.light`
потребуется новый захват со стеками.

Нормализатор CPU также поддерживает вариант `perf script`, где IP и символ листового кадра находятся в строке заголовка
выборки. В сводке `analysis.json` есть `parsedSamples`. Поля `reportedSamples` и `sampleCountMatchesReport`
добавляются, когда `perf report` даёт одно точное число. Несовпадение числа выборок получает статус `partial`, а ненулевая запись без разобранных стеков — `failed`.
Ошибка самого `perf report` тоже отражается через `analysisStatus: failed`; исходный trace сохраняется. Если есть
manifest захвата, но нет подтверждённого `.results.json`, анализ фиксирует `capture_incomplete` и статус из
`runs.jsonl`, а не пропускает незавершённый захват. Частичный разбор сопровождается предупреждениями о качестве. После
обновления CMakeWorkflow достаточно повторить `profile analyze RUN_DIRECTORY`, не перезапуская benchmark.
