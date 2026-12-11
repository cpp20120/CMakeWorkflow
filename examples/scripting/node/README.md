# Node.js workflow examples

Run these examples from a disposable copy of the matching fixture, with the CMakeWorkflow CLI built and the .NET SDK available:

| Scenario | Fixture root | Additional inputs |
| --- | --- | --- |
| `standalone` | `tests/fixtures/node-ecosystems/execution` | Node.js with bundled npm |
| `library` | `tests/fixtures/node-ecosystems/execution-projects` | Node.js with bundled npm, npm registry access |
| `pnpm` | `tests/fixtures/node-ecosystems/execution-projects/pnpm` | Admitted pnpm lock |
| `frontend` | `tests/fixtures/node-ecosystems/execution-projects` | Node.js with bundled npm, npm registry access |
| `matrix` | `tests/fixtures/node-ecosystems/execution` | Optional additional admitted Node.js locks. The current platform catalog has one Node.js version. |
| `extension` | `tests/fixtures/node-ecosystems/execution-projects` | One or more admitted VS Code locks and desktop access, or set `CMWF_EXAMPLE_XVFB=1` on a Host with Xvfb |

Keep the script in the checkout so its file-based project reference resolves. Set `ROOT` to the absolute path of the copied fixture, `NODE_LOCK` to the exact digest printed by the toolchain setup command, and `SCENARIO` to the selected row. For the VS Code example, append one or more VS Code distribution lock digests after the Node.js lock. See the [tooling commands](../../../docs/en/toolchains/node-workflows.md).

```sh
CMakeWorkflow script run examples/scripting/node/workflow.cs --approve --workspace "$ROOT" --request-id "example-$SCENARIO" -- "$SCENARIO" "$ROOT" "$NODE_LOCK"
```

The command prints the durable operation ID. Use `workflow node report` to see the terminal result, `workflow node artifacts` to list or download files, and `history runs` to query the Workspace History. Use a fresh fixture copy for a new run when the example produces project-relative files.
