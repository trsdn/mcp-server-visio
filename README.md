# VisioMcp

[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](https://opensource.org/licenses/MIT)
[![.NET](https://img.shields.io/badge/.NET-9-blue.svg)](https://dotnet.microsoft.com/download/dotnet/9.0)
[![Platform](https://img.shields.io/badge/platform-Windows-lightgrey.svg)](https://github.com/trsdn/mcp-server-visio)

Windows-first Visio automation through real desktop COM, exposed consistently through an MCP server, a CLI, and a VS Code extension.

## What this repo is today

`mcp-server-visio` is no longer just a renamed template. It already ships a validated Visio-native MVP with:

- document sessions
- page operations, including background pages and automatic layout
- layer management
- shape create/read/move/delete flows
- text read/write/find/replace
- ShapeSheet cell read/write and formula operations
- stencil master listing and master drop
- visible live mode so you can watch Visio while automation runs

These flows are exercised through focused integration tests and manual Visio smoke checks.

## Official surfaces

This repo treats all three entry points as first-class:

- **MCP Server** - best for conversational AI clients and rich tool discovery
- **CLI** (`visiocli`) - best for scripting, coding agents, and shell workflows
- **VS Code extension** - easiest on-ramp for GitHub Copilot inside VS Code

All new Visio work is expected to stay aligned across these surfaces.

## Current validated Visio MVP

| Domain | Status | Notes |
|---|---|---|
| File / Session | Validated | Create, open, list, save, close, visible mode |
| Page | Validated | List, read, create, rename, delete, background pages, auto-layout and routing settings |
| Layer | Validated | List, read, create, delete, shape membership, visibility/print/lock/color |
| Shape | Validated MVP | List, read, add basic shapes/text boxes, move/resize, delete |
| Text | Validated MVP | Get, set, find, replace, word count |
| Cell / ShapeSheet | Validated MVP | Read value, read formula, write value, set formula, curated cell listing |
| Stencil / Master | Validated MVP | List masters from installed stencils, drop master to page |

See `FEATURES.md` for the current feature inventory and migration backlog.

## Live mode

Visio automation can run hidden or visibly:

- MCP supports visible mode for "show me while you work" workflows
- CLI supports visible mode through `session create --show` and `session open --show`
- this is useful for debugging, demos, and side-by-side agent workflows

Example:

```powershell
visiocli -q session open C:\Work\diagram.vsdx --show
visiocli -q page list --session <session-id>
visiocli -q session close --session <session-id> --save
```

## Quick start

### Install the tools

```powershell
dotnet tool install --global VisioMcp.McpServer
dotnet tool install --global VisioMcp.CLI
```

More setup details: [docs/INSTALLATION.md](docs/INSTALLATION.md)

### CLI example

```powershell
visiocli -q session create C:\Work\process.vsdx
visiocli -q shape add-shape --session <session-id> --page-index 1 --left 1 --top 1 --width 2 --height 1 --auto-shape-type 1
visiocli -q text set --session <session-id> --page-index 1 --shape-name "Rectangle.1" --text "Start"
visiocli -q cell read --session <session-id> --page-index 1 --shape-name "Rectangle.1" --cell-name Width
visiocli -q session close --session <session-id> --save
```

## Page decisions and bounded shape edits

`visiocli choose` and the MCP `visio_choose` tool can suggest page actions for a goal. Plans are suggestion-only by default; `--execute` / `execute=true` runs the plan only when every step is selected and its arguments validate. If any step abstains or is invalid, nothing executes and the step reports its error. During execution, the first failure stops the plan; each step reports its model, execution status, result, and error. The plan is selected against the starting document state; execution re-resolves each page by ID or name immediately before its action so deletes do not stale later page indexes.

```powershell
$env:VISIOMCP_DECISIONS = "on"
visiocli -q choose -s <session-id> --goal "inspect the overview page" --allow-cloud
visiocli -q choose -s <session-id> --goal "Update the diagram" --steps '["Read the overview","Inspect the network"]' --allow-cloud
visiocli -q choose -s <session-id> --goal "Update the diagram" --steps '[{"text":"Delete the draft page"},{"text":"Rename the overview","args":{"name":"Final"}}]' --execute --allow-cloud
```

Steps are a JSON array of 1-10 strings or `{ "text": "...", "args": { ... } }` objects; text is 1-200 characters. Only `text` is sent to the model. `args` contains the chosen page action's real parameters (for example `name` for `page.set-name`); do not supply `pageIndex`, which is resolved from the current page list before execution. MCP accepts the same input as `steps` and uses `execute=true` to opt in.

Manage local settings with `visiocli decision status|enable|disable|reset|set`; for example, `visiocli decision set --preset ms11` (or `luna`), `visiocli decision set --account <gh-login> --escalate auto`, or `visiocli decision set --endpoint http://127.0.0.1:8080/decision --format decisions --auth none`. `decision set` with no options prints its usage and saves nothing. `--escalate` accepts `auto`, `luna`, `ms11`, `none` or a model id. Optionally override settings with `VISIOMCP_DECISION_ENDPOINT`, `VISIOMCP_DECISION_MODEL`, `VISIOMCP_DECISION_FORMAT` (`systemone` or `decisions`), and `VISIOMCP_DECISION_AUTH` (`gh`, `none`, or `env:VAR`). Cloud endpoints require an explicit `--allow-cloud` CLI flag or `allow_cloud=true` MCP argument. Page decisions use page labels and available page actions, not page contents.

`choose`, `run` and `verify` (and `visio_choose`, `visio_run`, `visio_verify`) accept `--model` (a model id or `ms11`/`luna`), `--account` and `--escalate` (`model`, `account`, `escalate` in MCP) to override the settings for that one request. Results include `timingsMs` in milliseconds (`collect`, `decide`, `execute` when executing, `total`).

```powershell
visiocli -q run -s <session-id> --goal "Tidy the diagram" --step "Lay out the network page" --step "Rename the draft page" --allow-cloud
visiocli -q run -s <session-id> --goal "Tidy the diagram" --steps-json steps.json --allow-cloud   # or --steps-json - to read stdin
visiocli -q verify -s <session-id> --expect "a page named Network exists" --allow-cloud
```

`run` executes 1-20 steps one at a time: each step reads the current page list (the same candidates as `choose`), picks one page and page action, and executes it with that step's `args` (same JSON shape and validation as `choose --steps`). The outcome is `completed`, `abstained`, `stuck` (same page and action again on an unchanged page list), `stale` (the page vanished twice) or `failed`, with `timingsMs` (`observe`, `decide`, `act`, `total`). `verify` checks an expectation against the current page names and shape counts and returns `verified`, `not-verified` or `uncertain` with `timingsMs` (`collect`, `decide`, `total`). Both exit 0 for every outcome and 1 only on errors. The optional [visiocli-fast launcher](src/VisioMcp.CLI/README.md#optional-local-nativeaot-launcher) runs decisions, sessions and batches through a warm CLI daemon.

### Let the model order approved shape edits

Instead of steps, pass `--allowed` as inline JSON, or pass the same array as `allowed` to `visio_run` with `session_id` and `goal`. Use this only for edits the user has approved. For example, with a known shape in the current session:

```powershell
visiocli -q run -s <session-id> --goal "Label the start before highlighting it" --allowed '[{"label":"Highlight the start","action":"shape.set-fill","args":{"pageIndex":1,"shapeName":"Rectangle.1","colorHex":"#008060"}},{"label":"Label the start","action":"text.set","args":{"pageIndex":1,"shapeName":"Rectangle.1","text":"Start"}}]'
```

Supply 1-20 distinct operations with unique public labels (1-200 characters). Every `args` object must contain exactly a positive integer `pageIndex`, the exact `shapeName`, and one non-blank string: `text` for `text.set` (replaces all shape text), `altText` for `shape.set-alt-text`, or `colorHex` (`#RRGGBB`) for `shape.set-fill`. The entire list is validated before any decision or edit; no pages or shapes are enumerated.

Only the goal, labels, action names and completion history go to the decision model. Keep identifiers and private values out of the goal and labels. Arguments and results stay local to the caller and Visio service. Cloud consent is still required. The model picks one complete operation at a time, never mixes targets and values, and may finish early. Check `completedSteps` and `steps` even on `completed`; a failure or abstention stops the run without undoing earlier edits.

### MCP example prompts

- "Create a new Visio diagram and add a page named Overview"
- "Drop a built-in master onto page 1 and label it Start"
- "Read the Width and PinX ShapeSheet cells for Rectangle.1"
- "Show me Visio while you work"
- "Suggest which page action best matches my goal"

## Architecture

VisioMcp uses real Windows COM automation against the Visio desktop application.

```
MCP Server  ----\
                 >---- VisioMcp Service ----> Visio COM automation
CLI         ----/

VS Code extension
  -> installs/registers the MCP server for GitHub Copilot
```

Key architectural properties:

- shared session management between MCP and CLI
- Visio-native COM control instead of file-only manipulation
- incremental generator-driven surfaces
- integration-first validation against the real desktop app

## Current migration posture

The repo still contains inherited legacy areas from the original PowerPoint-oriented bootstrap. The cleanup strategy is now:

- keep only truthful Visio-facing docs and package metadata
- port inherited surfaces to real Visio behavior where they make sense
- redesign domains that need a Visio-native API shape
- remove clearly misleading PowerPoint-only leftovers instead of documenting them as if they already worked

## Repository roadmap

The next major wave focuses on:

1. repo and GitHub surface cleanup
2. full inventory of inherited legacy surfaces
3. architecture decisions for broad Visio COM parity domains
4. incremental parity slices across Core, Service, CLI, MCP, and VS Code
5. release-readiness hardening

## Related docs

- [Feature inventory and migration status](FEATURES.md)
- [Installation guide](docs/INSTALLATION.md)
- [Visio COM reference](docs/VISIO-COM-REFERENCE.md)
- [CLI guide](src/VisioMcp.CLI/README.md)
- [MCP server guide](src/VisioMcp.McpServer/README.md)
- [VS Code extension guide](vscode-extension/README.md)
- [Skills overview](skills/README.md)

## Contributing

See [docs/CONTRIBUTING.md](docs/CONTRIBUTING.md).

## License

MIT. See [LICENSE](LICENSE).
