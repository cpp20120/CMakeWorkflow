# CMakeWorkflow documentation / Документация

Choose a language / Выберите язык:

| English                                           | Русский                                           |
|---------------------------------------------------|---------------------------------------------------|
| **[English documentation →](en/README.md)**       | **[Русская документация →](ru/README.md)**        |
| [Get started in 5 minutes](en/getting-started.md) | [Начало работы за 5 минут](ru/getting-started.md) |
| [CLI reference](en/reference/cli.md)                        | [Справочник CLI](ru/reference/cli.md)                          |
| [External .NET API](api/public-api.md)               | [Внешний .NET API](api/public-api.md)                 |
| [Workflows and manifests](en/workflows/workflows.md)        | [Workflow и манифесты](ru/workflows/workflows.md)              |
| [Typed recipes](en/workflows/recipes.md)                    | [Типизированные рецепты](ru/workflows/recipes.md)           |
| [Recovery and safe resumption](en/workflows/recovery.md)    | [Восстановление и продолжение](ru/workflows/recovery.md)       |

CMakeWorkflow is a **.NET 10 workflow orchestrator for CMake projects**, not a native build-system replacement. It
manages workflow dependencies, process lifetime, build-tree coordination, evidence/provenance and saved results; CMake
and its generator still manage compilation and native dependencies.

CMakeWorkflow — **оркестратор сценариев для CMake-проектов на .NET 10**, а не замена системе сборки. Он управляет
зависимостями между операциями, процессами, координацией build trees, происхождением результатов и сохранёнными
отчётами; компиляцией и native dependencies по-прежнему управляют CMake и generator.

Documentation describes the **current source checkout**. Not every installed binary or editor extension necessarily
exposes every command; check compatible versions before relying on advanced operations. Документация описывает **текущие
исходники**; установленная версия и расширение IDE могут отличаться.

## Engineering documentation / Инженерная документация

- [Architecture and repository layout / Архитектура и структура репозитория](architecture/)
- [Architecture decision records / Архитектурные решения (ADR)](adr/)
- [.NET API inventories / Реестры .NET API](api/)
- [Persistence and Cap’n Proto / Хранение данных и Cap’n Proto](persistence/)
- [Workspace lifecycle / Жизненный цикл рабочих пространств](workspace/)
- [Source snapshots / Снимки исходников](source/)
- [History verification / Проверки History](history/)
- [Campaign evidence / Результаты кампаний](campaigns/)
- [Host preparation / Подготовка Host](host/HOST_PREPARATION.md)
- [Licenses and RNG notices / Лицензии и уведомления о генераторах](legal/)
