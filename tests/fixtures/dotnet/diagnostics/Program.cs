using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;

Stopwatch interval = Stopwatch.StartNew();
while (interval.Elapsed < TimeSpan.FromSeconds(3))
{
    SampleAllocationAndCompute();
    Thread.Sleep(10);
}

[MethodImpl(MethodImplOptions.NoInlining)]
static void SampleAllocationAndCompute()
{
    byte[] data = new byte[128 * 1024];
    for (int i = 0; i < data.Length; i++)
    {
        data[i] = (byte)i;
    }

    GC.KeepAlive(data);
}
