# P11 trace-format fixtures

The inputs come from the MIT-licensed Microsoft Performance Tools for
Linux and Android repository at commit
[`ce6dda3aa0c29293d5eba323e093848e02671453`](https://github.com/microsoft/Microsoft-Performance-Tools-Linux-Android/tree/ce6dda3aa0c29293d5eba323e093848e02671453/TestData).

- `lttng-kernel-packet.ctf` contains the original kernel metadata and the
  first complete 1,048,576-byte packet from `kernel/channel0_0` of
  `TestData/LTTng/lttng-kernel-trace.ctf`. The source index gives the packet
  size. No event bytes were changed. It contains 17,246 events of 178 types.
  SHA-256 `018750154350963dc4b17ee333471191a10ea9b98a83a9f76ae231fc109ad231`.
- `perfetto-sampling.pftrace.gz` stores the complete
  `perfetto_trace_cpu_sampling_not_scoped.pftrace` using gzip. Uncompressed
  SHA-256 `d4a052f648e313eb33615199ccab73e2bfd11bc0001206dac9972f9e56f83b9d`.
- `perfetto-loss.pftrace.gz` stores the complete
  `test_trace.perfetto-trace` using gzip. Uncompressed SHA-256
  `3bf739ab2e1f82cd0fa7d6ae7cef940e93c382ace738115a7812c7e56f1100b3`.

The test runner decompresses both Perfetto inputs before exercising the
public import command. The fixtures' upstream license is included.
