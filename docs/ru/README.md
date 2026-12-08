# Документация CMakeWorkflow

**[Русский](README.md) · [English](../en/README.md) · [Выбор языка](../README.md)**

## Начать здесь

[Начало работы за 5 минут](getting-started.md) — сборка, планирование, запуск, отчёт, использование существующего build
tree.

## Справочник

| Раздел                                                        | О чём                                                       |
|---------------------------------------------------------------|-------------------------------------------------------------|
| [Архитектура](reference/architecture.md)                             | Границы CMake и runner, процессы, leases, provenance        |
| [Описание workflow в C#](workflows/scripting.md)                       | LINQ, манифесты и durable-запуск из .NET                    |
| [Манифесты workflow](workflows/workflows.md)                         | `contexts`, `nodes`, зависимости, ресурсы и `schemaVersion` |
| [Типизированные рецепты](workflows/recipes.md)                          | Генерация Benchmark, версии рецептов и Host preparation     |
| [CLI](reference/cli.md)                                              | Команды, ключи, коды возврата                               |
| [Внешний .NET API](../api/public-api.md)                           | Граница SDK, экспортируемые типы, сигнатуры и исходники     |
| [Результаты и History](history/results-and-history.md)             | JSONL, `run.json`, SQLite, сравнения, статистика            |
| [Recovery](workflows/recovery.md)                                    | `outcome_unknown`, `reconcile`, аудит и durability          |
| [Запуск процессов](workflows/process-execution.md)                      | Process DAG, явный resume, доказательства и одноразовый claim |
| [Расписания исторических бенчмарков](history/historical-scheduling.md) | PRNG, seed, блоки, парность, provenance и resume |
| [Профилирование и DagFlow](history/profiling-and-campaigns.md)     | Capture, analyze, replay и кампании                         |
| [Интеграции](reference/integrations.md)                              | Provisioning, target bridge, VS Code, ограничения проверок  |
| [Local Host IPC](host/host-ipc.md)                                 | JSON-RPC, Doctor, Fix, NativeAOT                            |
| [Удалённый Host: состояние](host/remote-host.md)                  | SSH SDK, durable-запуск, reconnect, отмена и проверки       |
| [ADR-0001: MSBuild](../adr/0001-msbuild-execution-backend.md) | Не внедрённое предложение альтернативного execution engine  |
| [ADR-0002: Host IPC (RU)](adr/0002-local-host-ipc.md)         | Решение об IPC и границы ответственности                    |

Требования для примера: .NET 10 SDK, CMake 3.26+, Ninja и компилятор C++. Из корня репозитория:

```sh
dotnet build CMakeWorkflow.slnx -c Release
dotnet src/CMakeWorkflow/bin/Release/net10.0/CMakeWorkflow.dll workflow plan examples/hello/workflow.json --json
dotnet src/CMakeWorkflow/bin/Release/net10.0/CMakeWorkflow.dll workflow run examples/hello/workflow.json --results-dir out/results --json
```

Для `workflow report` используйте каталог из события `runDirectory`, а не угадывайте имя run. Сведения о реальной
полноте проверки см. в [интеграциях](reference/integrations.md#проверки-и-ограничения-покрытия).
