# Microsoft binary perf fixture

`upstream.perf.data` is the unmodified
[upstream PerfDataUnitTest fixture](https://github.com/microsoft/Microsoft-Performance-Tools-Linux-Android/blob/ce6dda3aa0c29293d5eba323e093848e02671453/PerfDataUnitTest/TestData/perf.data)
from commit `ce6dda3aa0c29293d5eba323e093848e02671453`, redistributed under the
included MIT license. Its SHA-256 is
`c96371a56494942fcc7fe326a306b42ed11336bf2719ae919c1ac617b8d3e81b`. The
upstream Generic Events table test expects 1,003 rows. The recording also
contains 285 `sched:sched_switch` samples. It has no wakeup or periodic CPU
sampling source.

The CPU fixtures are unmodified x86-64 binary captures from Linux perf 7.3.6.
The frame-pointer and DWARF commands profiled the
[repository's CPU test workload](../../infrastructure/profile-live/profile-target.c).
Its executable was built with debug information and frame pointers. Use the
recorded addresses for portable checks. Resolving those addresses in perf
requires the original binaries at the recorded build IDs.

| Fixture | Recorded data | SHA-256 |
| --- | --- | --- |
| `cpu-fp.perf.data` | 52 `cpu-clock:u` samples with recorded callchains | `16d5f5a1c9cce083609ee75b91c5d8fb6e338a5736e156bf4720371473690c96` |
| `cpu-dwarf.perf.data` | 7 `cpu-clock:u` samples with user registers and stack bytes for offline unwinding | `0170b5ae7a77b3b3b76cd5b76fa9d72f365d611cc7a628d8e97036ae895b4443` |
| `cpu-zero.perf.data` | `cpu-clock:u` configured on a short command with a 100-second period and zero sample records | `494c9653e3a777a56949cc8d46b6f117d101785c33f4f18785275545d70c7f44` |

```sh
perf record -o cpu-fp.perf.data -e cpu-clock:u --user-callchains --call-graph fp --no-buildid-cache -F 19 -- ./profile-target
perf record -o cpu-dwarf.perf.data -e cpu-clock:u --user-callchains --call-graph dwarf,1024 --no-buildid-cache -F 3 -- ./profile-target
perf record -o cpu-zero.perf.data -e cpu-clock:u -c 100000000000 --no-buildid-cache -- /bin/true
```
