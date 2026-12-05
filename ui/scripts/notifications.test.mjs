import assert from 'node:assert/strict'
import test from 'node:test'
import { fileURLToPath } from 'node:url'
import { createServer } from 'vite'

test('real host notifications page, mark read and clear without mock entries', async () => {
  const entries = Array.from({ length: 205 }, (_, index) => ({
    id: 205 - index,
    type: '批量任务',
    level: 'warn',
    title: `任务 ${205 - index}`,
    detail: '执行完成',
    at: '2026-01-01T00:00:00Z',
    read: false,
  }))
  const calls = []
  let failRead = false
  globalThis.window = {
    setTimeout: () => 0,
    __DSH_TEST_BRIDGE__: ({ method, params }) => {
      calls.push({ method, params })
      if (method === 'getNotifications') {
        return { ok: true, data: {
          items: entries.slice(params.offset, params.offset + params.limit),
          total: entries.length,
          unread: entries.filter(item => !item.read).length,
        } }
      }
      if (method === 'markNotificationRead') {
        if (failRead) return { ok: false, code: 'E_INTERNAL', error: '通知数据库不可用' }
        for (const item of entries) if (params.id == null || item.id === params.id) item.read = true
        return { ok: true, data: { updated: true } }
      }
      if (method === 'clearNotifications') {
        entries.splice(0, entries.length)
        return { ok: true, data: { cleared: true } }
      }
      return { ok: false, code: 'E_UNKNOWN_METHOD', error: method }
    },
  }
  const server = await createServer({
    root: fileURLToPath(new URL('..', import.meta.url)),
    configFile: false,
    logLevel: 'silent',
    server: { middlewareMode: true },
    appType: 'custom',
  })

  try {
    const { useWorkbench } = await server.ssrLoadModule('/src/stores/workbench.ts')
    const w = useWorkbench()
    w.state.hostLinked = true
    w.state.mockFallback = false
    assert.deepEqual(w.state.notifications, [])

    w.openDrawer('notifications')
    await until(() => calls.some(call => call.method === 'getNotifications'))
    await until(() => w.state.notifications.length > 0)
    assert.equal(w.unread(), 205)
    assert.equal(w.state.notifications.length, 100)
    assert.equal(w.state.notifications[0].title, '任务 205')
    assert.ok(w.state.notifications.every(item => !item.title.includes('Mock')))

    await w.loadNotifications(200)
    assert.equal(w.state.notifications.length, 5)
    assert.equal(w.state.notifications[4].title, '任务 1')
    await w.markNotificationRead(1)
    assert.equal(w.unread(), 204)

    failRead = true
    await w.markAllRead()
    assert.equal(w.unread(), 204)
    assert.match(w.state.notificationsError, /通知数据库不可用/)

    failRead = false
    await w.markAllRead()
    assert.equal(w.unread(), 0)
    await w.clearNotifications()
    assert.equal(w.state.notifications.length, 0)
    assert.equal(entries.length, 0)
  } finally {
    await server.close()
    delete globalThis.window
  }
})

test('notification update event reaches subscribers without a pending request', async () => {
  let handler
  globalThis.window = {
    chrome: { webview: {
      postMessage() {},
      addEventListener: (_, listener) => { handler = listener },
      removeEventListener: (_, listener) => { if (handler === listener) handler = undefined },
    } },
  }
  const server = await createServer({
    root: fileURLToPath(new URL('..', import.meta.url)),
    configFile: false,
    logLevel: 'silent',
    server: { middlewareMode: true },
    appType: 'custom',
  })
  try {
    const { onNotificationsChanged } = await server.ssrLoadModule('/src/api.ts')
    let updates = 0
    const unsubscribe = onNotificationsChanged(() => { updates += 1 })
    handler({ data: { event: 'NOTIFICATIONS_UPDATED' } })
    assert.equal(updates, 1)
    unsubscribe()
    assert.equal(handler, undefined)
  } finally {
    await server.close()
    delete globalThis.window
  }
})

async function until(condition) {
  const deadline = Date.now() + 2000
  while (!condition() && Date.now() < deadline) await new Promise(resolve => setTimeout(resolve, 10))
  assert.ok(condition(), 'notification operation did not complete')
}
