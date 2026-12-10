"""Privileged acceptance; failures must fail the dispatch job, never skip."""
import json
from pathlib import Path
import subprocess
import sys


def run(cli, *args):
    return subprocess.check_output([str(cli), *map(str, args)], text=True, timeout=180)


def require(condition, message):
    if not condition:
        raise RuntimeError(message)


def load(path):
    return json.loads(path.read_text(encoding="utf-8"))


def metric(domain, name):
    return next(row for row in domain["measurements"] if row["name"] == name)


def verify(cli, build, base, backend):
    destination = base / backend
    run(cli, "profile", "run", "--build-dir", build, "--target", "profile-target",
        "--backend", backend, "--mode", "scheduler", "--repeats", "1",
        "--timeout-seconds", "30", "--results-dir", destination, "--", "--scheduler")
    reports = list(destination.rglob("analysis.json"))
    require(len(reports) == 1, f"{backend}: expected exactly one run report")
    report = reports[0]
    directory = report.parent
    rows = [row for row in load(report) if (row.get("traceEvidence") or {}).get("backend") == backend]
    require(len(rows) == 1, f"{backend}: expected exactly one capture")
    trace = rows[0]["traceEvidence"]
    domains = {row["domain"]: row for row in trace["analyses"]}
    target = domains["target-scheduling"]
    require(metric(target, "targetScheduledRunningTime")["value"] > 0,
            f"{backend}: target running time not reconstructed")
    require(metric(target, "targetWakeupLatency")["value"] > 0,
            f"{backend}: target wakeups not matched")
    require(metric(target, "targetReadyStateTime")["value"] > 0,
            f"{backend}: target ready time not reconstructed")
    sleep = "targetBlockedStateTime" if backend == "lttng" else "targetSleepStateTime"
    require(metric(target, sleep)["value"] > 0, f"{backend}: target sleep/blocked time unavailable")
    if backend == "lttng":
        require(metric(target, "targetProcessGenerations")["value"] == 1,
                "LTTng: ambiguous workload identity")
        detail = load(directory / domains["scheduling"]["artifact"])
        require(not detail["durationsWithheld"], "LTTng: lost or unsafe scheduler evidence")
    else:
        require(metric(domains["target-identity"], "targetProcessGenerations")["value"] == 1,
                "Perfetto: ambiguous workload identity")
        require(metric(domains["trace"], "positiveDataLossIndicators")["value"] == 0,
                "Perfetto: trace loss")
        require(metric(domains["trace"], "positiveErrorIndicators")["value"] == 0,
                "Perfetto: trace errors")
    run(cli, "profile", "analyze", directory)
    again = [row["traceEvidence"] for row in load(report)
             if (row.get("traceEvidence") or {}).get("backend") == backend]
    require(again == [trace], f"{backend}: offline replay changed evidence")
    db = destination / "history.sqlite"
    run(cli, "history", "import", directory, "--db", db, "--json")
    runs = json.loads(run(cli, "history", "runs", "--db", db, "--json"))
    require(len(runs) == 1, f"{backend}: History run not imported")
    history = json.loads(run(cli, "history", "show", runs[0]["id"], "--db", db, "--json"))
    artifact_type = "ctf-scheduler" if backend == "lttng" else "perfetto-evidence"
    require(any(row["type"] == artifact_type for row in history["artifacts"]),
            f"{backend}: normalized artifact missing from History")
    print(f"PASS {backend} capture/replay/History")


if __name__ == "__main__":
    cli, build, base = (Path(arg).resolve() for arg in sys.argv[1:])
    for backend in ("lttng", "perfetto"):
        verify(cli, build, base, backend)
