import assert from 'node:assert/strict'
import test from 'node:test'
import { fileURLToPath } from 'node:url'
import { createServer } from 'vite'

async function loadWorkbench(t) {
  const previousWindow = globalThis.window
  globalThis.window ??= { setTimeout: () => 1, clearTimeout: () => {} }
  t.after(() => {
    if (previousWindow === undefined) delete globalThis.window
    else globalThis.window = previousWindow
  })
  const server = await createServer({
    root: fileURLToPath(new URL('..', import.meta.url)),
    server: { middlewareMode: true },
    appType: 'custom',
    logLevel: 'silent',
  })
  t.after(() => server.close())
  const { useWorkbench } = await server.ssrLoadModule('/src/stores/workbench.ts')
  const workbench = useWorkbench()
  workbench.state.checkedIds = []
  workbench.state.selectMode = false
  workbench.state.selectionAnchorId = ''
  return workbench
}

test('Ctrl-click toggles batch membership and keeps batch mode active when empty', async (t) => {
  const workbench = await loadWorkbench(t)
  assert.equal(typeof workbench.selectComponentFromCard, 'function')

  workbench.selectComponentFromCard('B', { ctrlKey: true }, ['A', 'B', 'C'])
  assert.equal(workbench.state.selectMode, true)
  assert.deepEqual(workbench.state.checkedIds, ['B'])
  assert.equal(workbench.state.selectionAnchorId, 'B')

  workbench.selectComponentFromCard('B', { ctrlKey: true }, ['A', 'B', 'C'])
  assert.equal(workbench.state.selectMode, true)
  assert.deepEqual(workbench.state.checkedIds, [])
})

test('Shift-click selects the anchor range in current filtered order', async (t) => {
  const workbench = await loadWorkbench(t)
  assert.equal(typeof workbench.selectComponentFromCard, 'function')

  workbench.selectComponentFromCard('B', { ctrlKey: true }, ['A', 'B', 'C', 'D'])
  workbench.selectComponentFromCard('D', { shiftKey: true }, ['A', 'B', 'D', 'E'])

  assert.equal(workbench.state.selectMode, true)
  assert.deepEqual(workbench.state.checkedIds, ['B', 'D'])
  assert.equal(workbench.state.selectionAnchorId, 'B')
})

test('plain click exits batch mode and resets selection anchor', async (t) => {
  const workbench = await loadWorkbench(t)
  assert.equal(typeof workbench.selectComponentFromCard, 'function')
  workbench.state.selectMode = true
  workbench.state.checkedIds = ['A', 'B']

  workbench.selectComponentFromCard('C', {}, ['A', 'B', 'C'])

  assert.equal(workbench.state.selectMode, false)
  assert.deepEqual(workbench.state.checkedIds, [])
  assert.equal(workbench.state.selectionAnchorId, 'C')
})

test('select all replaces selection with filtered results and preserves it when filters change', async (t) => {
  const workbench = await loadWorkbench(t)
  const component = (id) => ({
    id,
    state: 'SYNCED',
    tone: 'success',
    severityRank: 0,
    branch: 'main',
    tag: null,
    mixedBranch: false,
    dirtyTotal: 0,
    untrackedTotal: 0,
    starred: false,
    repos: [],
    ci: 'NONE',
    lastActivityAt: null,
    incomplete: false,
  })
  workbench.state.components = [component('A'), component('B'), component('C')]
  workbench.state.sortBy = 'id'
  workbench.state.search = 'B'
  workbench.state.selectedComponentId = 'B'
  assert.deepEqual(workbench.visibleComponents().map((entry) => entry.id), ['B'])

  workbench.selectAllVisible()

  assert.deepEqual(workbench.state.checkedIds, ['B'])
  assert.equal(workbench.state.selectionAnchorId, 'B')

  workbench.state.search = 'C'
  assert.deepEqual(workbench.state.checkedIds, ['B'])
  workbench.selectAllVisible()
  assert.deepEqual(workbench.state.checkedIds, ['C'])
  assert.equal(workbench.state.selectionAnchorId, 'C')
})

test('global batch commands do not fall back to the focused component', async (t) => {
  const workbench = await loadWorkbench(t)
  workbench.state.selectedComponentId = 'B'
  workbench.state.selectMode = false
  workbench.state.checkedIds = []

  assert.equal(workbench.batchCommandsBlocked(), true)
  assert.equal(workbench.batchActionState('SYNC').enabled, false)

  workbench.requestBatch('SYNC')

  assert.equal(workbench.state.overlays.batchDialog, null)
  assert.equal(workbench.state.overlays.confirm, null)
})

test('a card quick action uses its explicit card target, not the focused component', async (t) => {
  const workbench = await loadWorkbench(t)
  workbench.state.selectedComponentId = 'B'
  workbench.state.components = [
    { id: 'A', branch: 'main', repos: [], state: 'SYNCED', severityRank: 0 },
    { id: 'B', branch: 'main', repos: [], state: 'SYNCED', severityRank: 0 },
  ]

  workbench.requestBatch('SYNC', ['A'])

  assert.equal(workbench.state.overlays.batchDialog?.title, 'SYNC 受控覆盖 · A')
})

test('card context actions retain their explicit component target after focus changes', async (t) => {
  const workbench = await loadWorkbench(t)
  workbench.state.components = [
    { id: 'A', branch: 'main', repos: [], state: 'SYNCED', severityRank: 0 },
    { id: 'B', branch: 'main', repos: [], state: 'SYNCED', severityRank: 0 },
  ]
  workbench.state.selectedComponentId = 'A'

  workbench.cardContextMenu({ clientX: 10, clientY: 10, preventDefault() {} }, 'A')
  const key = workbench.state.overlays.contextMenu.items.find((item) => item.key.startsWith('component.SYNC:')).key
  workbench.state.selectedComponentId = 'B'
  workbench.command(key)

  assert.equal(workbench.state.overlays.batchDialog?.title, 'SYNC 受控覆盖 · A')
})
