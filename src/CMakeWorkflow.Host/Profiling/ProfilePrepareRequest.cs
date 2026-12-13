namespace CMakeWorkflow.Host.Profiling;

public sealed record ProfilePrepareRequest(
    string RequestId,
    string ResultsDirectory,
    string Target,
    List<ProfileVariantRequest> Variants,
    int Repeats = 3,
    double TimeoutSeconds = 300,
    string Backend = "auto",
    string Mode = "cpu",
    string? Configuration = null,
    string? SourceDirectory = null,
    string? ConfigurePreset = null,
#pragma warning disable CA1819 // Preserve this existing array-valued SDK/DTO property and its serialization contract.
    string[]? Arguments = null
#pragma warning restore CA1819
    ,
    string? PmcEvents = null,
    int? PmcInterval = null,
    string? MemoryStallEvent = null);