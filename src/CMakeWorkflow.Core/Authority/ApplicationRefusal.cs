using System.Diagnostics.CodeAnalysis;

namespace CMakeWorkflow.Core.Authority;

[SuppressMessage("Design", "CA1064",
    Justification =
        "This internal application refusal may be translated by a transport to a closed error DTO and must not become a public exception contract.")]
[SuppressMessage("Design", "CA1032",
    Justification =
        "ApplicationRefusal carries a machine-readable refusal category; standard exception constructors cannot supply that category.")]
internal sealed class ApplicationRefusal(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}