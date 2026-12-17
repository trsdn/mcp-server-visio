# VisioMcp.CLI - Command-Line Interface for Visio Automation

[![NuGet](https://img.shields.io/nuget/v/VisioMcp.CLI.svg)](https://www.nuget.org/packages/VisioMcp.CLI)
[![Downloads](https://img.shields.io/nuget/dt/VisioMcp.CLI.svg)](https://www.nuget.org/packages/VisioMcp.CLI)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://opensource.org/licenses/MIT)

`VisioMcp.CLI` provides the `visiocli` command for scripting, coding-agent workflows, CI jobs, and local automation against Microsoft Visio on Windows.

> Install `VisioMcp.CLI` for the CLI surface. Install `VisioMcp.McpServer` separately when you also want the MCP server surface.

## Optional local NativeAOT launcher

With the matching managed `visiocli.exe` on PATH, .NET 10 SDK and Windows C++ build tools,
run `.\scripts\Install-FastCli.ps1` from the checkout. It installs `visiocli-fast.exe` beside the CLI.
Use `visiocli-fast -q session list`, `session open|create|save|close`, `choose`, `run` (including
`--allowed`), `verify` or `batch` (stdin, `--input`, `--stop-on-error`). The warm daemon runs the
existing command handlers. Decision settings and cloud consent still apply.

Set `VisioMcp_CLI_TRACE=1` to see the route on stderr. Cold/incompatible daemons, changed decision
settings, process-local `env:` authentication, help and unsupported commands use the managed CLI before stdin is read. The fast path
buffers output until completion; use the managed CLI for streaming or large batches (63 MiB encoded
request, 256 MiB reply). A lost reply is not retried: inspect state before resubmitting any write.

Windows x64 Release, managed .NET 9 vs .NET 10 NativeAOT, private headless service with no
drawings, Visio or model. Process launch to exit, median / nearest-rank p95 in ms, 24
alternating pairs per row after one excluded warm-up pair. Exit, stderr and JSON matched apart
from route trace.

| Workload | Managed | Native |
| --- | ---: | ---: |
| `-q session list` | 470.79 / 486.60 | 65.14 / 68.75 |
| `-q batch --stop-on-error`, five `session.list` lines on stdin | 520.16 / 532.61 | 64.68 / 67.47 |

## Best for

- coding agents that prefer compact CLI help over large MCP schemas
- repeatable scripts and PowerShell automation
- local validation of Visio workflows
- CI-style orchestration on Windows desktops with Visio installed

## Current validated Visio MVP

The recommended Visio-first path today is:

- `session` - create, open, close, list
- `page` - list, read, create, set-name, delete
- `shape` - list, read, add-shape, add-textbox, move-resize, delete
- `text` - get, set, find, replace, word-count
- `cell` - read, read-formula, write, set-formula, list
- `stencil` - list-masters, drop-master

These are the CLI flows currently covered by focused integration tests.

## Installation

```powershell
dotnet tool install --global VisioMcp.CLI
visiocli --version
visiocli --help
```

## Quick start

```powershell
# Create or open a diagram and capture the returned session id
visiocli -q session create C:\Work\process.vsdx
visiocli -q session open C:\Work\process.vsdx --show    # Open Visio visibly while you work

# Inspect pages
visiocli -q page list --session <session-id>

# Add a basic shape and label it
visiocli -q shape add-shape --session <session-id> --page-index 1 --left 1 --top 1 --width 2 --height 1 --auto-shape-type 1
visiocli -q text set --session <session-id> --page-index 1 --shape-name "Rectangle.1" --text "Start"

# Inspect or modify ShapeSheet cells
visiocli -q cell read --session <session-id> --page-index 1 --shape-name "Rectangle.1" --cell-name Width
visiocli -q cell write --session <session-id> --page-index 1 --shape-name "Rectangle.1" --cell-name Width --value 3

# Save and close
visiocli -q session close --session <session-id> --save
```

## Quiet mode

Use `-q` or `--quiet` when you want JSON-only output for scripts and coding agents.

## Batch execution

`visiocli batch` accepts a JSON array from a file or NDJSON from stdin and returns one
NDJSON result per command:

```powershell
@'
{"command":"diag.ping"}
{"command":"diag.echo","args":{"message":"hello"}}
'@ | visiocli -q batch
```

Batch requests execute sequentially over one reused daemon pipe/RPC connection. Ordinary
single-command invocations keep their existing one-command connection behavior. Service
errors continue by default (`--stop-on-error` stops on the first error); a pipe/RPC
transport failure always stops the batch. If a reply is lost after a command starts, the
result is reported as unknown, the command is not replayed, and the transport is closed.
Cancellation closes the batch connection and propagates to the caller; a request already
sent when cancellation occurs has an unknown outcome.

## Page selection and bounded shape edits

With `VISIOMCP_DECISIONS=on`, run `visiocli -q choose -s <id> --goal "Read the network page" --allow-cloud`.
Plan `--steps` accepts 1-10 strings or `{ "text": "...", "args": { ... } }` objects (step text is 1-200 characters). Only text is sent to the model. Add `--execute` to execute the plan only when every step is selected and its arguments validate; otherwise nothing executes and the invalid or abstained step reports an error. The first failure during execution stops later steps. Each selected page is re-resolved by ID or name immediately before its action, so page indexes shifted by an earlier delete stay correct. Supply action parameters such as `{"name":"Final"}` for `page.set-name`; do not provide `pageIndex`. Results include model/token/escalation data and per-step execution details. Cloud consent is still required for approved goals and page labels.

Manage settings with `visiocli decision status|enable|disable|reset|set [--preset ms11|luna] [--endpoint URL] [--format FORMAT] [--model MODEL] [--auth AUTH] [--account GH_LOGIN] [--escalate auto|luna|ms11|none|MODEL]`. `decision set` with no options prints its usage and saves nothing. The settings are stored at `%APPDATA%\visiomcp\decision.json` unless `VISIOMCP_DECISION_CONFIG` overrides the path.
Page selection rejects drawings over 50 pages rather than silently ignoring later pages.

`choose`, `run` and `verify` accept `--model`, `--account` and `--escalate` to override the settings for that request only; results include `timingsMs`.
`visiocli -q run -s <id> --goal "Tidy the diagram" --step "Lay out the network page" --step "Rename the draft page"` runs 1-20 steps one at a time (observe the page list, pick a page and page action, execute it with the step's args). `--steps-json <file|->` takes the same JSON array as `choose --steps`. Outcomes: `completed`, `abstained`, `stuck`, `stale`, `failed`.
`visiocli -q verify -s <id> --expect "a page named Network exists"` returns `verified`, `not-verified` or `uncertain` for the current page names and shape counts. Both exit 0 for every outcome and 1 only on errors.

For approved shape edits, use inline `--allowed` **instead of** `--step` or `--steps-json`:

```powershell
visiocli -q run -s <id> --goal "Label the start" --allowed '[{"label":"Set the start label","action":"text.set","args":{"pageIndex":1,"shapeName":"Rectangle.1","text":"Start"}}]'
```

Provide 1-20 distinct operations with unique public labels (1-200 characters). Use exactly a positive integer `pageIndex`, the exact `shapeName` and one non-blank string: `text` (`text.set`), `altText` (`shape.set-alt-text`) or `colorHex` (`shape.set-fill`, `#RRGGBB`). All arguments are checked before execution; there is no page or shape discovery. Only the goal, labels, action names and completion history reach the decision model; keep private data in `args`. Cloud endpoints still require `--allow-cloud`. The model chooses complete operations in any order, at most once each, and may finish early. Check `completedSteps` and `steps`; earlier edits are not rolled back.

## Notes

- page indices are 1-based
- shape names should be discovered with `shape list` before later commands target them
- stencil workflows are best when you already know the stencil path or first inspect it with `stencil list-masters`

## Migration note

This repository was bootstrapped from a PowerPoint-oriented foundation. Some legacy command groups still exist in the codebase, but the Visio-first recommended workflow for new automation is the MVP surface listed above.

## Requirements

- Windows
- Microsoft Visio desktop installed

## Related

- [Repository](https://github.com/trsdn/mcp-server-visio)
- [Installation Guide](https://github.com/trsdn/mcp-server-visio/blob/main/docs/INSTALLATION.md)
- [MCP Server README](https://github.com/trsdn/mcp-server-visio/blob/main/src/VisioMcp.McpServer/README.md)
- [Feature Reference](https://github.com/trsdn/mcp-server-visio/blob/main/FEATURES.md)
