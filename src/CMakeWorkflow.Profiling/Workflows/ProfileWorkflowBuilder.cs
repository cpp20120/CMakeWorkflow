using System.Globalization;
using System.Text.RegularExpressions;
using CMakeWorkflow.CMake.Planning;
using CMakeWorkflow.CMake.Recipes;
using CMakeWorkflow.Contracts.Recipes;
using CMakeWorkflow.Contracts.Workflows;

namespace CMakeWorkflow.Profiling.Workflows;

// Single typed graph builder for the CLI and the local Host. It does no I/O and
// does not start a build or profiler. The caller owns persistence and admission.
/// <summary>Creates configured/adopted build contexts, serial timings and exclusive profiler captures.</summary>
/// <remarks>
/// Pure in-memory graph construction: no filesystem access, build, target execution or profiler launch.
/// The caller owns manifest persistence, Host path authorization, planning and durable admission.
/// At execution time, builds/configuration can mutate native trees and run/profile/test commands can have external effects.
/// Recovery must use verified checkpoints and must not replay uncertain running nodes blindly.
/// </remarks>
public static class ProfileWorkflowBuilder
{
    /// <summary>Validates recipe inputs and returns a new mutable schema-v2 workflow definition.</summary>
    /// <remarks>
    /// Throws for invalid inputs before returning a graph. Returning a document does not establish target existence,
    /// profiler availability or permission to execute. The planner and runtime remain authoritative.
    /// </remarks>
    public static WorkflowDocument Build(IReadOnlyList<ProfileVariant> variants, string target,
        string? sourceDirectory, string? configuration, string? configurePreset,
        int repeats, double timeoutSeconds, IReadOnlyList<string> arguments,
        string backend = "auto", string mode = "cpu", string? capturePlatform = null,
        string? pmcEvents = null, int? pmcInterval = null, string? memoryStallEvent = null)
    {
        ArgumentNullException.ThrowIfNull(variants);
        ArgumentNullException.ThrowIfNull(arguments);
        if (variants.Count is < 1 or > 32)
        {
            throw new ArgumentException("Profile requires 1..32 variants.");
        }

        if (string.IsNullOrWhiteSpace(target))
        {
            throw new ArgumentException("Profile target is required.");
        }

        if (repeats is < 1 or > 100)
        {
            throw new ArgumentException("--repeats must be between 1 and 100.");
        }

        if (!double.IsFinite(timeoutSeconds) || timeoutSeconds is <= 0 or > 86400)
        {
            throw new ArgumentException("--timeout-seconds must be positive and at most one day.");
        }

        if (mode is not ("cpu" or "scheduler" or "counters" or "diagnostic"))
        {
            throw new ArgumentException("--mode must be cpu, scheduler, counters or diagnostic.");
        }

        if (backend is not ("auto" or "perf" or "etw" or "instruments" or "lttng" or "perfetto"))
        {
            throw new ArgumentException("Unknown profiler backend.");
        }

        if (capturePlatform is not (null or "linux" or "windows" or "macos"))
        {
            throw new ArgumentException("Profile capture platform must be linux, windows or macos.");
        }

        bool linuxScheduler = backend is "lttng" or "perfetto";
        if (linuxScheduler && mode != "scheduler")
        {
            throw new ArgumentException("LTTng and Perfetto live recording require scheduler mode.");
        }

        if (capturePlatform is not null && backend != "auto" && (linuxScheduler
                ? capturePlatform != "linux"
                : backend != (capturePlatform switch { "linux" => "perf", "windows" => "etw", _ => "instruments" })))
        {
            throw new ArgumentException("Profiler backend does not match the capture platform.");
        }

        if (configurePreset is not null && (variants.Count != 1 || sourceDirectory is null))
        {
            throw new ArgumentException("A configured profile requires one variant and a source directory.");
        }

        if (variants.Any(v => !Regex.IsMatch(v.Name, "^[a-z][a-z0-9_]*$", RegexOptions.CultureInvariant)
                              || !Path.IsPathFullyQualified(v.BuildDirectory)))
        {
            throw new ArgumentException("Profile variants require lowercase names and absolute build directories.");
        }

        if (variants.Select(v => v.Name).Distinct(StringComparer.Ordinal).Count() != variants.Count
            || variants.Select(v => Path.GetFullPath(v.BuildDirectory)).Distinct(WorkflowPlanner.PathComparer)
                .Count() != variants.Count)
        {
            throw new ArgumentException("Profile variants require unique names and build directories.");
        }

        string timeout = timeoutSeconds.ToString(CultureInfo.InvariantCulture);
        Dictionary<string, WorkflowContext> contexts = new(StringComparer.Ordinal);
        List<WorkflowNode> nodes = [];
        foreach (ProfileVariant variant in variants)
        {
            contexts[variant.Name] = new WorkflowContext
            {
                BuildDirectory = variant.BuildDirectory,
                SourceDirectory = sourceDirectory,
                Configuration = configuration,
                ConfigurePreset = configurePreset,
                Mode = configurePreset is null ? "adopt" : "managed",
                ProvenancePolicy = configurePreset is null ? "allowUnverified" : "strict"
            };
            if (configurePreset is not null)
            {
                nodes.Add(new WorkflowNode { Id = "configure", Kind = "configure", Context = variant.Name });
            }

            nodes.Add(new WorkflowNode
            {
                Id = "build_" + variant.Name,
                Kind = "build",
                Context = variant.Name,
                Target = target,
                DependsOn = configurePreset is null ? [] : ["configure"]
            });
        }

        List<string> allBuilds = [.. nodes.Where(x => x.Kind == "build").Select(x => x.Id)];
        string previous = nodes.Last().Id;
        bool firstTiming = true;
        for (int repeat = 1; repeat <= repeats; repeat++)
        {
            // Alternate variants between timing rounds to reduce thermal drift.
            IEnumerable<ProfileVariant> order = repeat % 2 == 1 ? variants : variants.Reverse();
            foreach (ProfileVariant? variant in order)
            {
                string buildId = "build_" + variant.Name;
                string id = $"timing_{variant.Name}_{repeat}";
                nodes.Add(new WorkflowNode
                {
                    Id = id,
                    Kind = "run",
                    From = buildId,
                    DependsOn = firstTiming ? [.. allBuilds] : [previous],
                    Arguments = [.. arguments],
                    TimeoutSeconds = timeoutSeconds,
                    Resources = ["measurement-host"]
                });
                previous = id;
                firstTiming = false;
            }
        }

        bool diagnostic = mode == "diagnostic";
        bool linux = capturePlatform is null ? OperatingSystem.IsLinux() : capturePlatform == "linux";
        bool windows = capturePlatform is null ? OperatingSystem.IsWindows() : capturePlatform == "windows";
        if (linux && (backend is "auto" or "perf") && mode != "counters")
        {
            foreach (ProfileVariant variant in variants)
            {
                string id = "counters_" + variant.Name;
                nodes.Add(ProfileWorkflowNodes.ProfileNode(id, "build_" + variant.Name, previous,
                    arguments, timeoutSeconds, timeout, backend, "counters"));
                previous = id;
            }
        }

        foreach (ProfileVariant variant in variants)
        {
            string buildId = "build_" + variant.Name;
            string captureId = (mode == "counters" ? "counters_" : "capture_") + variant.Name;
            nodes.Add(ProfileWorkflowNodes.ProfileNode(captureId, buildId, previous, arguments, timeoutSeconds, timeout,
                backend, diagnostic ? "cpu" : mode));
            previous = captureId;
            if (diagnostic && (linux || windows))
            {
                string schedulerId = "scheduler_" + variant.Name;
                nodes.Add(ProfileWorkflowNodes.ProfileNode(schedulerId, buildId, previous, arguments,
                    timeoutSeconds, timeout, backend, "scheduler"));
                previous = schedulerId;
            }
        }

        foreach (WorkflowNode node in nodes.Where(n => n.Kind == "profile" && n.Options["mode"] == "counters"))
        {
            if (pmcEvents is not null)
            {
                node.Options["pmcEvents"] = pmcEvents;
            }

            if (pmcInterval is { } interval)
            {
                node.Options["pmcInterval"] = interval.ToString(CultureInfo.InvariantCulture);
            }

            if (memoryStallEvent is not null)
            {
                node.Options["memoryStallEvent"] = memoryStallEvent;
            }
        }

        if (pmcEvents is not null || pmcInterval is not null || memoryStallEvent is not null)
        {
            if (!nodes.Any(n => n.Kind == "profile" && n.Options["mode"] == "counters"))
            {
                throw new ArgumentException("Counter options require a counters capture.");
            }

            if ((pmcEvents is not null || pmcInterval is not null)
                && (!windows || backend is not ("auto" or "etw")))
            {
                throw new ArgumentException("PMC options require ETW counters mode on Windows.");
            }

            if (pmcEvents is not null)
            {
                string[] names = pmcEvents.Split(',', StringSplitOptions.TrimEntries);
                if (names.Length is < 1 or > 4 || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() !=
                                               names.Length
                                               || names.Any(n => n.Length is < 1 or > 128 || n.Any(c =>
                                                   !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.'))))
                {
                    throw new ArgumentException("PMC events require 1–4 distinct published source names.");
                }
            }

            if (pmcInterval is < 4096)
            {
                throw new ArgumentException("PMC interval must be >= 4096.");
            }
        }

        return new WorkflowDocument { SchemaVersion = 2, Contexts = contexts, Nodes = nodes };
    }
}