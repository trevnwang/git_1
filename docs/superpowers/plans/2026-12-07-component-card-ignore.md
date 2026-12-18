# Component Card Ignore Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add a confirmed right-click action that stops managing an entire component, leaves its four local repositories intact, moves them to the read-only unmanaged folder group, and blocks further writes.

**Architecture:** Reuse `component_management` and `STOP_MANAGE`; do not add a second ignore store. Filter stopped components from managed snapshots and the folder-tree component index, guard Host write APIs, and re-check queued job items immediately before execution.

**Tech Stack:** Vue 3/TypeScript, C#/.NET 10/WPF Host, SQLite `component_management`, xUnit and Node test runner.

**Spec:** `docs/superpowers/specs/2026-12-07-component-card-ignore-design.md`

## Global Constraints

- Ignore targets the whole virtual component (Design/Impl/MIL/SIL), not one physical repository.
- Preserve all local directories and contents; perform no Git or Gitea write as part of ignoring.
- A stopped component is absent from managed cards and appears under the folder view’s `UNBOUND_GROUP`, read-only and outside component aggregation.
- Use `STOP_MANAGE`; do not add a separate ignore table or configuration file.
- Require confirmation before applying the card context-menu action.
- Never force-stop a Git operation already running; skip not-yet-started job items for a newly unmanaged component and continue other components.
- Re-nanagement uses the existing component bind/management flow.

## Review Focus

- **Cancel vs confirm:** cancel must leave management state unchanged and submit no Host call; test in `component-ignore.test.mjs`.
- **Virtual group vs physical folders:** all four repo directories must move together to `UNBOUND_GROUP`; test in `HostCommandRouterTests`.
- **Direct Host calls:** hidden UI is not authorization; test single, batch, pull-review, retry, undo, and restore write entry points for an unmanaged component.
- **Queued-job race:** allow the current item to finish, skip later items for that component, and continue unaffected component items; test with a gated `GitCli` in `JobEngineTests`.
- **Legacy data and recovery:** no management row means managed for compatibility; an explicit stopped/deleted row must be enforced, storage failures must fail closed, and binding again restores visibility; test in `JobEngineTests`.

---

## File Map

- `reqs/SRS.md`: add the card-ignore requirement and align card, folder-view, and component-management semantics.
- `ui/src/stores/workbench.ts`: add an explicit card-ID context action and confirmation using existing `unbindComponent(..., 'STOP_MANAGE')`.
- `src/MbdGitTool.Host/Services/ComponentManagementService.cs`: expose a fail-closed management-state query while retaining legacy “no row means managed” behavior.
- `src/MbdGitTool.Host/Bridge/HostCommandRouter.cs`: filter the folder-tree index and guard direct write routes.
- `src/MbdGitTool.Host/Services/JobEngine.cs`: reject newly submitted unmanaged targets and skip pending items if management changes after enqueue.
- `tests/MbdGitTool.Host.Tests/HostCommandRouterTests.cs`, `JobEngineTests.cs`: assert view filtering, operation refusal, audit/job outcomes, and recovery.
- `ui/scripts/component-ignore.test.mjs`: cover card context target, confirmation/cancel, and successful STOP_MANAGE dispatch.

## Task 1: Specify the behavior and add the card action

**Files:**
- Modify: `reqs/SRS.md` (table of contents, new FR-CARD-06, FR-OP-12 and FR-FOLDER-01 alignment)
- Modify: `docs/m2b-ac-op-gap.md` (add AC-OP-36 acceptance gap)
- Modify: `ui/src/stores/workbench.ts`
- Create: `ui/scripts/component-ignore.test.mjs`

**Interfaces:**
- Consume: `api.unbindComponent(componentId, 'STOP_MANAGE')`, `openConfirm(ConfirmVm)`, `cardContextMenu(event, componentId)`.
- Produce: a context-menu key carrying the explicit component ID; confirmation cancellation makes zero API calls; confirmation dispatches exactly one STOP_MANAGE for that ID.

- [ ] **Step 1: Write failing UI store tests** for the menu item, explicit target after focus changes, cancel (zero API calls), and confirm (one STOP_MANAGE call).
- [ ] **Step 2: Run** `node --test ui/scripts/component-ignore.test.mjs`; expect the new menu/confirmation assertions to fail.
- [ ] **Step 3: Implement** the explicit `card.ignore:<encoded-componentId>` command and a confirmation body that says the four folders are kept and no remote write occurs.
- [ ] **Step 4: Update SRS** with a new FR-CARD requirement and revise FR-OP-12/FR-FOLDER-01 without conflating this with FR-BOARD-06’s unbound-repository ignore-with-reason feature.
- [ ] **Step 5: Re-run** `node --test ui/scripts/component-ignore.test.mjs`; expect all new assertions to pass.

## Task 2: Project stopped components into the unmanaged folder view

**Files:**
- Modify: `src/MbdGitTool.Host/Services/ComponentManagementService.cs`
- Modify: `src/MbdGitTool.Host/Bridge/HostCommandRouter.cs`
- Test: `tests/MbdGitTool.Host.Tests/HostCommandRouterTests.cs`

**Interfaces:**
- Produce: `ComponentManagementService.IsManaged(string componentId)`; absent rows return `true`, stopped/deleted rows return `false`, and unavailable management storage fails closed.
- Consume: filtered snapshots via `ApplyManagementFilter`; build a `SnapshotIndex` for `WorkspaceTreeService` from the same managed-only component projection.

- [ ] **Step 1: Add failing Host tests**: after STOP_MANAGE, the component is absent from managed snapshots; each physical repo appears in the folder tree’s `UNBOUND_GROUP`; no repository directory contents change.
- [ ] **Step 2: Run** the focused Host tests and verify the folder-tree assertion fails before implementation.
- [ ] **Step 3: Implement** the management query and use the managed-only index for folder-tree reads; invalidate cached tree generations when bind/unbind state changes.
- [ ] **Step 4: Re-run** the focused Host tests and verify managed snapshots and folder-tree projections pass.

## Task 3: Enforce STOP_MANAGE at Host write boundaries

**Files:**
- Modify: `src/MbdGitTool.Host/Bridge/HostCommandRouter.cs`
- Modify: `src/MbdGitTool.Host/Services/ComponentManagementService.cs`
- Test: `tests/MbdGitTool.Host.Tests/HostCommandRouterTests.cs`

**Interfaces:**
- Consume: `IsManaged(componentId)` from Task 2.
- Produce: a shared Host guard returning `E_ACTION_NOT_ALLOWED` for stopped components; apply it to `runRepoAction`, `runBatch`, `beginPullReview`/`executePullReview`, `retryFailed`, `undoCreate`, and `restoreBackupRef`. Keep `unbindComponent`/component-management flows available for recovery and explicit local deletion.

- [ ] **Step 1: Add failing tests** for each write route; ignored targets must be rejected before Git, network, job enqueue, or restore mutation.
- [ ] **Step 2: Run** the focused Host tests and verify they fail because the existing routes resolve against the unfiltered index.
- [ ] **Step 3: Implement** a common management guard before dispatching each write route; return the existing action-not-allowed error with a clear stopped-component message.
- [ ] **Step 4: Re-run** the route tests and assert zero Git calls/jobs for rejected requests.

## Task 4: Re-check management state for queued jobs

**Files:**
- Modify: `src/MbdGitTool.Host/Services/JobEngine.cs`
- Modify: `src/MbdGitTool.Host/Bridge/HostCommandRouter.cs`
- Test: `tests/MbdGitTool.Host.Tests/JobEngineTests.cs`

**Interfaces:**
- Consume: a `Func<string, bool>` management-state callback wired from `ComponentManagementService.IsManaged`.
- Produce: before a pending item transitions to RUNNING, re-check management; if stopped, mark that item SKIPPED with `E_ACTION_NOT_ALLOWED`, write its normal terminal audit, and run no Git command.

- [ ] **Step 1: Add a gated-worker regression test**: hold one item in execution, STOP_MANAGE its component, release the item, and assert the current item finishes, remaining items for that component are skipped, and another component continues.
- [ ] **Step 2: Run** the focused JobEngine test and verify it fails before the worker re-check exists.
- [ ] **Step 3: Implement** the per-item management check immediately before the existing Pending→Running transition.
- [ ] **Step 4: Re-run** the test and verify persisted item states, error codes, audit, and no Git call for skipped items.

## Task 5: Final verification

**Files:**
- Verify: `reqs/SRS.md`, `ui/scripts/component-ignore.test.mjs`, related Host tests.

- [ ] Run `node --test ui/scripts/component-ignore.test.mjs`.
- [ ] Run related Host tests covering the new routes, folder tree, STOP_MANAGE, and job queue behavior.
- [ ] Run `dotnet build MbdGitTool.sln` and `git diff --check`.
- [ ] Verify manual WPF right-click/confirmation and recovery from Component Management; record that true WPF validation remains pending if not run.
