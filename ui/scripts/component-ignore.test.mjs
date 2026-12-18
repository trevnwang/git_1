import assert from 'node:assert/strict'
import test from 'node:test'
import { fileURLToPath } from 'node:url'
import { createServer } from 'vite'

async function loadWorkbench(t) {
  const previousWindow = globalThis.window
  globalThis.window ??= { setTimeout, clearTimeout }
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
  const [{ useWorkbench }, { api }] = await Promise.all([
    server.ssrLoadModule('/src/stores/workbench.ts'),
    server.ssrLoadModule('/src/api.ts'),
  ])
  return { workbench: useWorkbench(), api }
}

function contextMenuEvent() {
  return { clientX: 16, clientY: 24, preventDefault() {} }
}

test('card ignore requires confirmation and retains the explicit card target', async (t) => {
  const { workbench, api } = await loadWorkbench(t)
  const calls = []
  api.unbindComponent = async (...args) => { calls.push(args) }
  workbench.state.selectedComponentId = 'CF100A_First'
  workbench.state.refreshing = true

  workbench.cardContextMenu(contextMenuEvent(), 'CF100A_First')
  const ignoreItem = workbench.state.overlays.contextMenu.items.find((item) => item.key.startsWith('card.ignore:'))
  assert.ok(ignoreItem)
  assert.match(ignoreItem.label, /忽略/)

  workbench.closeContextMenu()
  workbench.state.selectedComponentId = 'CF200A_Second'
  workbench.command(ignoreItem.key)

  const confirm = workbench.state.overlays.confirm
  assert.ok(confirm)
  assert.match(confirm.body, /CF100A_First/)
  assert.match(confirm.body, /不删除|保留/)
  assert.deepEqual(calls, [])

  confirm.onConfirm()
  await new Promise((resolve) => setTimeout(resolve, 0))

  assert.deepEqual(calls, [['CF100A_First', 'STOP_MANAGE', undefined]])
})

test('canceling card ignore leaves management unchanged', async (t) => {
  const { workbench, api } = await loadWorkbench(t)
  const calls = []
  api.unbindComponent = async (...args) => { calls.push(args) }
  workbench.state.selectedComponentId = 'CF100A_First'
  workbench.state.refreshing = true

  workbench.cardContextMenu(contextMenuEvent(), 'CF100A_First')
  const ignoreItem = workbench.state.overlays.contextMenu.items.find((item) => item.key.startsWith('card.ignore:'))
  assert.ok(ignoreItem)
  workbench.closeContextMenu()
  workbench.command(ignoreItem.key)

  workbench.state.overlays.confirm.onCancel()
  await new Promise((resolve) => setTimeout(resolve, 0))

  assert.deepEqual(calls, [])
})
