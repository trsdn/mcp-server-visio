# VisioMcp - Model Context Protocol Server for Visio

<!-- mcp-name: io.github.trsdn/mcp-server-visio -->
mcp-name: io.github.trsdn/mcp-server-visio

[![NuGet](https://img.shields.io/nuget/v/VisioMcp.McpServer.svg)](https://www.nuget.org/packages/VisioMcp.McpServer)
[![NuGet Downloads](https://img.shields.io/nuget/dt/VisioMcp.McpServer.svg)](https://www.nuget.org/packages/VisioMcp.McpServer)
[![GitHub](https://img.shields.io/badge/GitHub-Repository-blue.svg)](https://github.com/trsdn/mcp-server-visio)

`VisioMcp.McpServer` exposes Microsoft Visio automation to MCP clients such as GitHub Copilot, Claude Desktop, Cursor, Cline, and Windsurf.

## Best for

- conversational AI clients that benefit from rich tool schemas
- iterative diagram-building workflows
- shared-session automation together with the CLI

## Current validated Visio MVP

The recommended MCP workflow today is centered on:

- `file` for session lifecycle
- `page` for page management
- `shape` for basic shape creation and movement
- `text` for labels and search/replace
- `cell` for ShapeSheet-backed value and formula editing
- `stencil` for installed stencil master discovery and dropping

Direct MCP-oriented integration tests currently cover `page`, `text`, `cell`, and `stencil`.

## Installation

```powershell
dotnet tool install --global VisioMcp.McpServer
```

Optional, if you also want the scripting surface:

```powershell
dotnet tool install --global VisioMcp.CLI
```

## Example MCP-style workflows

- open or create a `.vsdx` file
- list pages and inspect one page
- add a shape or text box to a page
- set text on the created shape
- read or write ShapeSheet cells like `Width`, `Height`, `PinX`, and `PinY`
- list masters from a stencil and drop one onto a page

## Page decisions and bounded shape edits

The `visio_choose` tool takes a session ID and goal, then suggests a page target and action. Its optional `steps` array accepts 1-10 strings or `{ "text": "...", "args": { ... } }` objects (text is 1-200 characters). Only text is sent to the decision model. By default the tool only suggests; set `execute=true` to run the plan only when every step is selected and its arguments validate. If any step abstains or is invalid, nothing executes and that step reports an error. Once execution starts, the first failure stops later steps. Each step reports its model, execution status, result, and error. Plans use the starting document state; execution re-resolves each target by page ID or name immediately before its operation, so index shifts after deletions are handled. Provide action-specific args such as `{"name":"Final"}` for `page.set-name`, but never `pageIndex`. Decision support is disabled unless `VISIOMCP_DECISIONS=on`; optionally override the endpoint and model with `VISIOMCP_DECISION_ENDPOINT` and `VISIOMCP_DECISION_MODEL`. `VISIOMCP_DECISION_FORMAT` accepts `systemone` or `decisions`, and `VISIOMCP_DECISION_AUTH` accepts `gh`, `none`, or `env:VAR`. Set `allow_cloud=true` on the tool call to permit a cloud endpoint; the default is false. The tool supplies bounded page labels and page actions, not page shape contents.

`visio_run` (destructive) takes `session_id`, `goal` and 1-20 `steps` of the same shape and runs them one at a time: each step reads the current page list, picks a page and page action and executes it with that step's args. Its `outcome` is `completed`, `abstained`, `stuck`, `stale` or `failed`. `visio_verify` (read-only) takes `session_id` and an `expectation` (max 500 characters) and returns `verified`, `not-verified` or `uncertain` for the current page names and shape counts. All three tools accept optional `model` (a model id or `ms11`/`luna`), `account` and `escalate` that override the decision settings for that call only, and return `timingsMs`.

For approved shape edits, pass `allowed` **instead of** `steps` to `visio_run`:

```json
{"session_id":"<id>","goal":"Label the start","allowed":[{"label":"Set the start label","action":"text.set","args":{"pageIndex":1,"shapeName":"Rectangle.1","text":"Start"}}]}
```

Give 1-20 distinct operations with unique public labels (1-200 characters). Each `args` must contain exactly a positive integer `pageIndex`, the exact `shapeName` and one non-blank string: `text` (`text.set`), `altText` (`shape.set-alt-text`) or `colorHex` (`shape.set-fill`, `#RRGGBB`). The whole list is validated first, without page or shape discovery. Only the goal, labels, action names and completion history go to the decision model; keep identifiers and values in `args`. Cloud endpoints still require `allow_cloud=true`. The model chooses complete edits in any order, at most once each, and may finish early. Check `completedSteps` and `steps`; earlier edits are not rolled back.

## Requirements

- Windows
- Microsoft Visio desktop installed

## Architecture note

The MCP server and CLI are equal entry points. Both forward into the shared `VisioMcp.Service`, which manages the live Visio session and keeps behavior aligned across both surfaces.

## Migration note

This repository started from a PowerPoint-oriented template. Legacy categories still exist during migration, but the Visio-first path for new clients is the MVP surface described above.

## Related

- [Repository](https://github.com/trsdn/mcp-server-visio)
- [Installation Guide](https://github.com/trsdn/mcp-server-visio/blob/main/docs/INSTALLATION.md)
- [CLI README](https://github.com/trsdn/mcp-server-visio/blob/main/src/VisioMcp.CLI/README.md)
- [Feature Reference](https://github.com/trsdn/mcp-server-visio/blob/main/FEATURES.md)
