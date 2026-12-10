namespace CMakeWorkflow.Profiling.Analysis;

internal static class SchedulerInterval
{
    internal static bool TryDuration(long start, long end, out long nanoseconds)
    {
        nanoseconds = 0;
        if (start > end || (start < 0 && end > long.MaxValue + start))
        {
            return false;
        }

        nanoseconds = end - start;
        return true;
    }
}
