namespace CMakeWorkflow.CMake.Planning;

// Manifest syntax only; runtime admission remains the responsibility of the executor.
internal static class WorkflowConstraintSyntax
{
    internal static bool ValidCpuSet(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (string piece in text.Split(','))
        {
            if (piece.Length == 0 || piece.Any(c => !char.IsAsciiDigit(c) && c != '-'))
            {
                return false;
            }

            string[] range = piece.Split('-');
            if (range.Length is < 1 or > 2 || !int.TryParse(range[0], out int first)
                                           || first < 0 || first > 8191)
            {
                return false;
            }

            if (range.Length == 2 && (!int.TryParse(range[1], out int last)
                                      || last < first || last > 8191))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool ValidCompilerCacheProfileName(string value) => value.Length is >= 1 and <= 64
                                                                        && char.IsAsciiLetterOrDigit(value[0])
                                                                        && value.All(c =>
                                                                            char.IsAsciiLetterOrDigit(c) ||
                                                                            c is '_' or '-');
}