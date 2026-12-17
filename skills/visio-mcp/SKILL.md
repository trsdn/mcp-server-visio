---
name: visio-mcp
description: >
  Automate Microsoft Visio on Windows via COM interop. Use when creating, reading,
  or modifying Visio diagrams. Best current support covers sessions, pages,
  auto-layout, shapes, containers, callouts, text, ShapeSheet cells, data recordsets,
  validation, and stencil masters.
  Triggers: Visio, vsdx, diagram, page, shape, container, callout, stencil, ShapeSheet, validation.
---

# Visio MCP Server Skill

Provides 218 generated operations via Model Context Protocol. The current Visio MVP is centered on document sessions, pages, auto-layout, shapes, containers, callouts, text, ShapeSheet cells, data recordsets, validation, and stencil masters. The MCP Server forwards all requests to the shared VisioMcp Service, enabling session sharing with CLI.

## Choosing a page

Use a known page directly. Otherwise prefer `visio_choose(session_id:...,goal:...)`
once in the same Visio session instead of UIA. With `VISIOMCP_DECISIONS=on`,
pass `allow_cloud:true` for already approved goals and page labels without asking
again. Loopback needs no cloud flag. Pass `steps:[...]` (1-10 strings or `{text,args}` objects; each text is 1-200 characters) to resolve a plan in one call. Only step text goes to the model; args contain real page-action parameters, such as `{"name":"Final"}` for `page.set-name`. Do not include `pageIndex`.
Without `execute:true`, the plan is suggestion-only. Set `execute:true` only when the user requested the edits; the plan runs only if every step is selected and its args validate. If any step abstains or is invalid, nothing executes and that step reports an error. Once execution starts, the first failure stops later steps. Execution resolves each page again by ID or name immediately before its operation, so indexes shifted by an earlier delete are safe. Check per-step `executed`, `result`, and `error`. On abstention, disabled decisions or over 50 pages, do not guess; narrow locally.
For several requested edits in sequence, `visio_run(session_id:...,goal:...,steps:[...])` (1-20 steps, same shape as `visio_choose` steps) observes the pages, picks a page and action and executes each step with its args. Check `outcome` (`completed`, `abstained`, `stuck`, `stale`, `failed`) and each step's `result`/`error`.
To confirm the page list afterwards, `visio_verify(session_id:...,expectation:...)` returns `verified`, `not-verified` or `uncertain`.
`visio_choose`, `visio_run` and `visio_verify` accept optional `model` (a model id or `ms11`/`luna`), `account` and `escalate` to override the decision settings for that call only; results include `timingsMs`.

### Ordering approved shape edits

Instead of `steps`, use `visio_run(session_id:...,goal:...,allowed:[{"label":"Label the start","action":"text.set","args":{"pageIndex":1,"shapeName":"Rectangle.1","text":"Start"}}])` only for user-approved edits on known shapes. Supply 1-20 distinct edits with unique public labels (1-200 characters). Exact args: positive `pageIndex`, exact `shapeName` and non-blank `text` (`text.set`), `altText` (`shape.set-alt-text`) or `colorHex` (`shape.set-fill`, `#RRGGBB`). All are validated first; no discovery. Keep identifiers and values in `args`: only the goal, labels, action names and completion history reach the decision model. Cloud use still requires `allow_cloud:true`. The model chooses whole edits at most once each and may finish early; check `completedSteps` and `steps` before continuing.

## Workflow Checklist

| Step | Tool | Action | When |
|------|------|--------|------|
| 1. Open file | `file` | `open` or `create` | Always first |
| 2. Manage pages | `page` | `list`, `create`, `read` | Choose the working page |
| 3. Add shapes | `shape` or `stencil` | `add-shape`, `add-textbox`, `drop-master` | Add diagram elements |
| 4. Connect shapes | `shape` | `connect-shapes` | Add dynamic connectors that stay attached |
| 5. Add structure | `container` | `drop`, `add-member`, `drop-callout` | Keep independent shapes organized or annotated |
| 6. Tidy only if requested | `page` | `layout-selection`, `layout-page` | Auto-layout moves shapes; prefer selection scope |
| 7. Edit text | `text` | `get`, `set`, `find`, `replace` | Update labels |
| 8. Edit cells | `cell` | `read`, `write`, `set-formula` | Adjust ShapeSheet-backed geometry |
| 9. Link data or validate | `data_recordset`, `validation` | `link-shape`, `validate` | When checking or data-linking a finished diagram |
| 10. Save & close | `file` | `close` with `save: true` | Always last |

## Preconditions

- Windows host with Microsoft Visio installed
- Use full Windows paths: `C:\Users\Name\Documents\Diagram.vsdx`
- Visio files should not be open in another Visio instance during automation

## Large Diagram Pattern

For larger builds, use a **single controlling client** with these logical phases:

1. Plan
2. Execute
3. Verify
4. Improve

Important:

- Keep this orchestration in the client, not in the MCP server
- Use normal sequential MCP calls
- Do **not** assume MCP batch execution or subagents are available

## Page and Shape Workflow

Use `page`, `shape`, `container`, `text`, `cell`, and `stencil` together for the current Visio MVP:

```
1. page(action: 'create', pageName: 'Overview')  → Add a page if needed
2. shape(action: 'add-shape', pageIndex: 1, ...)  → Draw a basic shape
3. text(action: 'set', pageIndex: 1, shapeName: 'Rectangle.1', text: 'Start')  → Label it
4. cell(action: 'write', pageIndex: 1, shapeName: 'Rectangle.1', cellName: 'Width', value: '3')  → Refine geometry
5. stencil(action: 'drop-master', pageIndex: 1, stencilPath: '...', masterName: 'Rectangle', xPosition: 2, yPosition: 2)  → Use a built-in master
6. container(action: 'drop', pageIndex: 1, targetShapeName: 'Rectangle.1')  → Keep related shapes independent but structurally associated
7. page(action: 'layout-selection', pageIndex: 1, shapeNames: 'Rectangle.1,Rectangle.2')  → Tidy selected connected shapes only when requested
```

**Note:** Shape names should be discovered with `shape(list)` before later operations target them.
**Warning:** `page(layout-page)` and `page(layout-selection)` reposition shapes. Use `shape(connect-shapes)` when the goal is only to connect existing shapes.

## CRITICAL: Execution Rules (MUST FOLLOW)

### Rule 1: NEVER Ask Clarifying Questions

**STOP.** If you're about to ask "Which file?", "What table?", "Where should I put this?" - DON'T.

| Bad (Asking) | Good (Discovering) |
|--------------|-------------------|
| "Which Visio file should I use?" | `file(list)` → use the open session |
| "What shapes are on this page?" | `shape(list)` → discover shapes |
| "Which page has the content?" | `page(list)` → inspect pages |
| "Which master should I drop?" | `stencil(list-masters)` → inspect the stencil |

**You have tools to answer your own questions. USE THEM.**

### Rule 2: Always End With a Text Summary

**NEVER end your turn with only a tool call.** After completing all operations, always provide a brief text message confirming what was done. Silent tool-call-only responses are incomplete.

### Rule 3: Build Pages Incrementally

Build the diagram in inspectable steps:

| Element | Property | Example |
|---------|----------|---------|
| Page | Name | `Overview` |
| Shape | Geometry | `PinX`, `PinY`, `Width`, `Height` |
| Text | Label | task or connector text |
| Master | Stencil source | built-in Visio stencil |

**Workflow:**
```
1. page create/list (select target page)
2. shape or stencil drop (add visual elements)
3. text set (add content)
4. cell write/set-formula (fine tune geometry)
```

### Rule 4: Prefer Pages and Stencils Over Slide-era Concepts

Prefer Visio-native pages, masters, and ShapeSheet cells. Avoid slide-era assumptions when a page, stencil, or cell workflow exists.

### Rule 5: Session Lifecycle

```
1. file(action: 'open', path: '...')  → sessionId
2. All operations use sessionId
3. file(action: 'close', save: true)  → saves and closes
```

**Unclosed sessions leave Visio processes running, locking files.**

### Rule 6: Use Stencil Masters When Available

Diagram shapes often come from stencils:

```
Step 1: stencil(action: 'list-masters', stencilPath: '...')  → Discover master names
Step 2: stencil(action: 'drop-master', pageIndex: 1, masterName: '...')  → Drop the master
Step 3: text(action: 'set', ...) or cell(action: 'write', ...)  → Customize it
```

### Rule 7: Use ShapeSheet Cells Deliberately

Use `cell` for core geometry and formula-backed editing:

```
1. cell(action: 'read', cellName: 'Width')  → Inspect the current value
2. cell(action: 'write', cellName: 'Width', value: '3')  → Set a literal value
3. cell(action: 'set-formula', cellName: 'PinX', formula: 'GUARD(Width*0.5)')  → Set a formula
```

Use universal-style cell names where possible and verify with a follow-up `cell(read)` or `cell(list)`.

### Rule 8: Targeted Updates Over Delete-Rebuild

- **Prefer**: Modifying page, shape, text, or cell properties directly
- **Avoid**: Deleting and recreating whole pages or shapes unless necessary

**Why:** Preserves names, formulas, and downstream references.

### Rule 9: Follow suggestedNextActions

Error responses include actionable hints:
```json
{
  "success": false,
  "errorMessage": "Shape 'Rectangle.1' not found on page 1",
  "suggestedNextActions": ["shape(action: 'list', pageIndex: 1)"]
}
```

### Rule 10: Verify Actual Visio State After Changes

After writes, read back the page, shape, text, or cell you changed:

```
1. shape(list) or shape(read) after creating shapes
2. text(get) after writing labels
3. cell(read) after geometry or formula changes
```

**When NOT needed:** trivial read-only inspection workflows.

## Tool Selection Quick Reference

| Task | Tool | Key Action |
|------|------|------------|
| Create/open/save diagrams | `file` | open, create, close |
| Create/manage pages | `page` | create, list, read |
| Add/modify shapes | `shape` | add-shape, add-textbox, move-resize, delete |
| Manage containers and callouts | `container` | drop, add-member, list-members, drop-callout |
| Set text content | `text` | set, get |
| Edit ShapeSheet cells | `cell` | read, write, set-formula |
| Use stencil masters | `stencil` | list-masters, drop-master |

## Reference Documentation

See `references/` for detailed guidance:

- [Core execution rules and LLM guidelines](./references/behavioral-rules.md)
- [Generation pipeline](./references/generation-pipeline.md)
- [Visible session mode](./references/visible-session-mode.md)

For design catalog data (archetypes, palettes, grids, and styles), use the `design` tool:
- `design(list-archetypes)` / `design(get-archetype)` — Primary unified archetype surface with curated layout guidance plus learned subtypes and concrete sanitized example details when local reference data is available
- `design(list-palettes)` / `design(get-palette)` — Color palettes with hex values
- `design(list-layout-grids)` / `design(get-layout-grid)` — Exact positioning coordinates
- `design(list-style-profiles)` / `design(get-style-profile)` — Style configurations
- `design(get-context-model)` — Context → density mapping
- `design(get-icon-shapes)` — Native shape icon catalog

Reference examples are exposed only as sanitized ids/details embedded in `design(get-archetype)`. Raw filenames and source provenance remain in local gitignored reference data and never appear in MCP responses.
