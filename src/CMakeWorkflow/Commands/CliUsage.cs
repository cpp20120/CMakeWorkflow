using CMakeWorkflow.Host;

namespace CMakeWorkflow.Commands;

internal static class CliUsage
{
    internal static int Write()
    {
        Console.Error.WriteLine(
            "Usage: CMakeWorkflow <new|restore|configure|build|test|run|benchmark|profile|pack|doctor|inspect> [--help]\n" +
            "       CMakeWorkflow plugin author TRUSTED_ASSEMBLY NEW_WORKFLOW_JSON\n" +
            "       CMakeWorkflow kit <list|show|current|use|clear|plan|lock|verify|doctor> [--help]\n" +
            "       CMakeWorkflow format|lint|analyze [--help]\n" +
            "Usage: CMakeWorkflow project new SDK NAME DIRECTORY [--sdk-version VERSION] [--variants] [--environment-lock SHA256]\n" +
            "       CMakeWorkflow project config <list|plan|lock|verify|workflow> DIRECTORY [--profile NAME|--matrix] [--overrides FILE] [--plan-sha SHA256] [--variant ID]\n" +
            "       CMakeWorkflow project tooling <plan|doctor|setup> [--json] [--yes --plan-sha SHA256]\n" +
            "       CMakeWorkflow project sdk <list|plan|lock|verify|workflow> [DIRECTORY] [--plan-sha SHA256]\n" +
            "       CMakeWorkflow script <compose|plan|run> FILE.cs (use script help for options)\n" +
            "Usage: CMakeWorkflow remote <start|find|status|inspect|events|report|artifacts|download|cancel> --destination USER@HOST --endpoint REMOTE_SOCKET --workspace REMOTE_DIR ...\n" +
            "       CMakeWorkflow experiment <plan|deps|run|report|compare|download> (use experiment help for options)\n" +
            "       CMakeWorkflow pipeline storage plan LEDGER PLAN\n" +
            "       CMakeWorkflow pipeline storage apply LEDGER PLAN SHA256 BACKUP --offline\n" +
            "       CMakeWorkflow remote stash --operation ID --store LOCAL_CAS (use remote help for transport options)\n" +
            "Usage: CMakeWorkflow cas STORE <show|fetch|pin|unpin|drop-action|gc> ...\n" +
            "Usage: CMakeWorkflow host serve --endpoint PATH | host <doctor|fix> --endpoint PATH [--workspace DIR] [--profile NAME] [--tool-policy AllowSystem|ManagedOnly] [--json]; fix: [--yes|--dry-run] [--pm NAME] [--no-fallback]\n" +
            "       CMakeWorkflow host <status|queue|resources> --endpoint PATH [--workspace DIR] [--json]\n" +
            "       CMakeWorkflow " + HostServiceCommand.Usage + "\n" +
            "Usage: CMakeWorkflow history <import|runs|show|metrics|query|compare|detect|host-summary> ...\n" +
            "Usage: CMakeWorkflow env <doctor|plan|setup> REQUIREMENTS.json [--json] [--yes --plan-sha SHA256] [--allow-system-changes]\n" +
            "Usage: CMakeWorkflow tooling <list|doctor|plan|setup> [profile...] [--profile NAME] [--json] [--pm auto|none|apt|pacman|dnf|brew|winget] [--install-dir PATH] [--no-fallback] [--tool-policy AllowSystem|ManagedOnly] [--plan-sha SHA] [--dry-run] [--yes]\n" +
            "       CMakeWorkflow tooling lock [--write] | tooling vcpkg plan PROJECT | tooling vcpkg install PROJECT --yes --plan-sha SHA\n" +
            "       CMakeWorkflow tooling catalog | installed | resolve --profile NAME | lock --profile NAME [--approve-sha SHA] | verify --environment-lock SHA\n" +
            "       CMakeWorkflow tooling provision discover | plan REQUEST.json | apply PLAN.json --plan-sha SHA | reconcile PLAN.json --plan-sha SHA\n" +
            "Usage: CMakeWorkflow dagflow mutation run --suite NAME [--source-dir DIR]\n" +
            "       CMakeWorkflow dagflow mutation storage plan RUN PLAN\n" +
            "       CMakeWorkflow dagflow mutation storage apply RUN PLAN SHA256 BACKUP --offline\n" +
            "       CMakeWorkflow dagflow fuzz seed --layer NAME [--source-dir DIR]\n" +
            "       CMakeWorkflow dagflow fuzz run --build-dir DIR --layer NAME [--duration SECONDS] [--corpus DIR] [--replay-only]\n" +
            "       CMakeWorkflow dagflow fuzz <triage|merge> --run-dir DIR [--coverage (merge only)]\n" +
            "       CMakeWorkflow dagflow fuzz corpus-storage plan RUN PLAN\n" +
            "       CMakeWorkflow dagflow fuzz corpus-storage apply RUN PLAN SHA256 BACKUP_FILE --offline\n" +
            "       CMakeWorkflow dagflow fuzz storage plan RUN PLAN\n" +
            "       CMakeWorkflow dagflow fuzz storage apply RUN PLAN SHA256 BACKUP --offline\n" +
            "       CMakeWorkflow dagflow weak-memory run --protocol NAME --relacy DIR\n" +
            "       CMakeWorkflow dagflow weak-memory storage plan RUN PLAN\n" +
            "       CMakeWorkflow dagflow weak-memory storage apply RUN PLAN SHA256 BACKUP --offline\n" +
            "       CMakeWorkflow dagflow profile run --build-dir DIR --target NAME [--repeats N] [--backend auto|perf|etw|instruments|lttng|perfetto] [--mode cpu|scheduler|counters|allocations]\n" +
            "       CMakeWorkflow dagflow profile run --variant NAME=DIR --variant NAME=DIR --target NAME [--repeats N]\n" +
            "       CMakeWorkflow dagflow profile analyze RUN_DIRECTORY\n" +
            "       CMakeWorkflow dagflow profile import <lttng|perfetto> TRACE RUN_DIRECTORY [--target-pid PID]\n" +
            "       CMakeWorkflow dagflow profile flamegraph PERF_DATA OUTPUT_JSON\n" +
            "       CMakeWorkflow dagflow profile render-historical DIRECTORY\n" +
            "       CMakeWorkflow dagflow profile historical-storage plan RUN PLAN\n" +
            "       CMakeWorkflow dagflow profile historical-storage apply RUN PLAN SHA256 BACKUP --offline\n" +
            "       CMakeWorkflow dagflow profile run-historical --source-dir DIR --output DIR [--trials N] [--stat-trials N] [--jobs N] [--resume]\n" +
            "                  [--shuffle-algorithm ID] [--seeds 42,1337,2026] [--schedule-strategy ID] [--shuffle-scope block|global]\n" +
            "       CMakeWorkflow profile replay BASELINE_DIR CANDIDATE_DIR --node ID [--case NAME] [--harness INDEX] [--backend auto|perf|etw] [--results-dir DIR] [--html]\n" +
            "Usage: CMakeWorkflow context inspect BUILD_DIR [--json]\n" +
            "       CMakeWorkflow target <build|invoke|run|resolve> --build-dir DIR --target NAME [--config CONFIG] [--prepared] [--json for resolve] [-- executable-args...]\n" +
            "  build: request a known native executable/library target through CMake\n" +
            "  run:   build (or verify prepared target), then execute the binary\n" +
            "  resolve: only inspect the CMake File API codemodel; never build\n" +
            "  invoke: intentionally invoke any target, including utility/campaign targets\n" +
            "  --prepared: only for a CMake custom target with a DEPENDS edge\n" +
            "       CMakeWorkflow workflow sequence --build-dir DIR --first TARGET --second TARGET\n" +
            "         [--config CONFIG] [--first-arg ARG]... [--second-arg ARG]...\n" +
            "         [--controller-build-dir DIR] (only when invoked by a CMake build target)\n" +
            "  workflow sequence: build first, execute first, build second, execute second\n" +
            "       CMakeWorkflow workflow <plan|run> FILE [--only NODE]... [--jobs N] [--json] [--history-db PATH] [--no-history]\n" +
            "       CMakeWorkflow workflow generate benchmark --build-dir DIR --target TARGET --repeats N --timeout-seconds N --output FILE [--config CONFIG] [-- PROGRAM_ARG...]\n" +
            "       CMakeWorkflow workflow generate <profile|test-matrix|build-matrix|benchmark-matrix> [OPTIONS|--recipe FILE] --output FILE\n" +
            "       CMakeWorkflow workflow report RUN_DIRECTORY [--json|--html]\n" +
            "       CMakeWorkflow history matrix|sweep --metric NAME [--run ID] [--db PATH] --html OUTPUT.html\n" +
            "       CMakeWorkflow history runs --metric NAME [FILTERS] --html OUTPUT.html\n" +
            "       CMakeWorkflow history compare|detect BASELINE_ID CANDIDATE_ID [OPTIONS] --html OUTPUT.html\n" +
            "       CMakeWorkflow workspace [--catalog DIR] create NAME --tenant UUID --owner UUID --operation UUID\n" +
            "       CMakeWorkflow workspace [--catalog DIR] lifecycle <migrate --offline|inspect ID|receipt UUID>\n" +
            "       CMakeWorkflow workspace [--catalog DIR] archive plan ID ARCHIVE PLAN --operation UUID --offline\n" +
            "       CMakeWorkflow workspace [--catalog DIR] archive verify ARCHIVE --archive-sha SHA256\n" +
            "       CMakeWorkflow workspace [--catalog DIR] <restore|retirement> plan ARCHIVE PLAN --archive-sha SHA256 --operation UUID --offline\n" +
            "       CMakeWorkflow workspace [--catalog DIR] <archive|restore|retirement> apply PLAN --plan-sha SHA256 --operation UUID --offline\n" +
            "       CMakeWorkflow workspace [--catalog DIR] restore resume UUID --offline\n" +
            "       CMakeWorkflow workspace [--catalog DIR] list | inspect ID | verify ID | storage list ID\n" +
            "       CMakeWorkflow workspace [--catalog DIR] projects ID ROOT [node] [--json]\n" +
            "       CMakeWorkflow workflow node inspect ROOT [PROJECT] | plan ROOT MANIFEST\n" +
            "       CMakeWorkflow workflow node run ROOT MANIFEST RESULTS REQUEST [--jobs N]\n" +
            "       CMakeWorkflow workflow node <report|cancel|artifacts> ROOT OPERATION [ARTIFACT TARGET]\n" +
            "       CMakeWorkflow workflow node tests failed EVIDENCE | compare BEFORE AFTER\n" +
            "       CMakeWorkflow workspace [--catalog DIR] projects ID ROOT dotnet [PROJECT] [--lock SHA256 --evaluate]\n" +
            "       CMakeWorkflow workflow dotnet inspect ROOT [PROJECT] [--lock SHA256 --evaluate] | plan ROOT MANIFEST\n" +
            "       CMakeWorkflow workflow dotnet run ROOT MANIFEST RESULTS REQUEST [--jobs N]\n" +
            "       CMakeWorkflow workflow dotnet <report|cancel|artifacts> ROOT OPERATION [ARTIFACT TARGET]\n" +
            "       CMakeWorkflow workflow dotnet binlog ROOT BINLOG --lock SHA256\n" +
            "       CMakeWorkflow workflow dotnet dependencies ROOT ASSETS [--lockfile LOCKFILE]\n" +
            "       CMakeWorkflow tooling dotnet [--catalog DIR] <plan|setup> ID ROOT PROJECT [--sdk-version VERSION]\n" +
            "              [--runtime microsoft-net|aspnetcore|windows-desktop [--runtime-version VERSION]] [--workload ID]\n" +
            "       CMakeWorkflow tooling dotnet [--catalog DIR] verify ID --lock SHA256 --offline [--inventory] [--json]\n" +
            "       CMakeWorkflow tooling vscode <plan|setup> CHANNEL [--yes --selection-sha SHA256]\n" +
            "       CMakeWorkflow tooling vscode verify SHA256 --offline\n" +
            "       CMakeWorkflow tooling node [--catalog DIR] <plan|setup> ID ROOT PROJECT [--lock SHA256]\n" +
            "         [--runtime-version VERSION] [--manager npm|pnpm|yarn] [--manager-version VERSION]\n" +
            "         setup requires --yes --selection-sha SHA256\n" +
            "       CMakeWorkflow tooling node [--catalog DIR] verify ID --lock SHA256 --offline [--json]\n" +
            "       CMakeWorkflow workspace [--catalog DIR] adopt plan ID DEPLOYMENT PLAN --operation UUID --offline\n" +
            "       CMakeWorkflow workspace [--catalog DIR] adopt apply PLAN --plan-sha SHA256 --offline\n" +
            "       CMakeWorkflow workspace [--catalog DIR] ownership inspect ID [--offline]\n" +
            "       CMakeWorkflow workspace [--catalog DIR] graph <inspect|verify> ID [--resource DOMAIN_ID KIND NATIVE_ID] [--offline] [--max-resources N] [--max-references N] [--max-read-bytes N]\n" +
            "       CMakeWorkflow workspace [--catalog DIR] graph coverage ID [--offline] [--workspace ID]...\n" +
            "       CMakeWorkflow workspace [--catalog DIR] retention <roots|inspect|verify> ID [--offline] [--workspace ID]... [--expected-generation SHA256]\n" +
            "       CMakeWorkflow workspace [--catalog DIR] retention explain ID DOMAIN_ID KIND NATIVE_ID --offline [--workspace ID]...\n" +
            "       CMakeWorkflow workspace [--catalog DIR] retention evaluate ID [--offline] [--workspace ID]...\n" +
            "       CMakeWorkflow workspace [--catalog DIR] retention migrate --offline\n" +
            "       CMakeWorkflow workspace [--catalog DIR] gc migrate --offline | capabilities ID | status ID SHA256 | receipt OPERATION\n" +
            "       CMakeWorkflow workspace [--catalog DIR] gc <inspect|candidates> ID --offline [--workspace ID] [--domain ID] [--family Blob|Document]\n" +
            "       CMakeWorkflow workspace [--catalog DIR] gc explain ID DOMAIN_ID KIND NATIVE_ID --offline\n" +
            "       CMakeWorkflow workspace [--catalog DIR] gc plan ID PLAN --operation UUID --offline | show PLAN | verify PLAN --offline\n" +
            "       CMakeWorkflow workspace [--catalog DIR] gc approve PLAN --plan-sha SHA256 --operation UUID --principal UUID\n" +
            "       CMakeWorkflow workspace [--catalog DIR] gc apply PLAN --plan-sha SHA256 --operation UUID [--approval UUID] --offline\n" +
            "       CMakeWorkflow workspace [--catalog DIR] gc execution <inspect|status|receipt> OPERATION_UUID\n" +
            "       CMakeWorkflow workspace [--catalog DIR] gc execution <reconcile|resume|abandon> OPERATION_UUID --offline | execution migrate --offline\n" +
            "       CMakeWorkflow workspace [--catalog DIR] retention policy <list|inspect|plan|apply|activate> ...\n" +
            "       CMakeWorkflow workspace [--catalog DIR] retention pin <add|list|inspect|release> ...\n" +
            "       CMakeWorkflow workspace [--catalog DIR] retention lease <acquire|list|inspect|renew|release> ...\n" +
            "       CMakeWorkflow workspace [--catalog DIR] retention reconcile ID MUTATION\n" +
            "       CMakeWorkflow workspace [--catalog DIR] graph references ID DOMAIN_ID KIND NATIVE_ID [--offline]\n" +
            "       CMakeWorkflow workspace [--catalog DIR] storage probe KIND ROOT --offline\n" +
            "       CMakeWorkflow workspace [--catalog DIR] storage register ID REVISION BINDING DOMAIN KIND ROOT SCHEMA CAPABILITIES TENANT AUTHORITY MODE OPERATION [CONTRACT] --offline\n" +
            "       CMakeWorkflow workflow init WORKSPACE (init-binary alias)\n" +
            "       CMakeWorkflow workflow storage-inspect WORKSPACE\n" +
            "       CMakeWorkflow workflow storage plan WORKSPACE PLAN --offline [--include-external]\n" +
            "       CMakeWorkflow workflow storage apply WORKSPACE PLAN SHA256 BACKUP --offline\n" +
            "       CMakeWorkflow workflow storage backup WORKSPACE BACKUP --offline [--include-external]\n" +
            "       CMakeWorkflow workflow storage verify BACKUP SHA256\n" +
            "       CMakeWorkflow workflow storage restore WORKSPACE BACKUP SHA256 --offline --confirm-no-later-effects\n" +
            "       CMakeWorkflow workflow pack-binary JSON_SOURCE FRAME_OUTPUT\n" +
            "       CMakeWorkflow workflow run-binary WORKSPACE FRAME SHA256 REQUEST_ID RESULTS\n" +
            "       CMakeWorkflow workflow <binary-info|binary-export-json> WORKSPACE OPERATION_ID\n" +
            "       CMakeWorkflow workflow archive WORKSPACE OPERATION_ID CAS_DIRECTORY\n" +
            "       CMakeWorkflow workflow resume RUN_DIRECTORY\n" +
            "       CMakeWorkflow workflow reconcile RUN_DIRECTORY [--node ID] --decision succeeded|retry\n" +
            "         --reason TEXT --expected-checkpoint SHA256 --confirm-stopped [--json]\n" +
            "         [--results-dir DIR] [--controller-build-dir DIR]\n" +
            "  plan: validate and show the selected DAG without building or running\n" +
            "  run: execute dependencies, retain logs and write run.json");
        return 2;
    }
}