import assert from 'node:assert/strict'
import test from 'node:test'
import { fileURLToPath } from 'node:url'
import { createServer } from 'vite'

test('a successful local commit surfaces the failed fetch warning', async () => {
  globalThis.window = {
    setTimeout: () => 0,
    __DSH_TEST_BRIDGE__: ({ method }) => {
      if (method === 'runRepoAction') return { ok: true, data: {
        accepted: true, action: 'COMMIT', postHead: 'abcdef123456',
        warning: 'FETCH 失败：远端不可达；远端状态未更新',
      } }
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
    w.state.components = [{ id: 'Alpha', repos: [{
      repoType: 'IMPL', repoName: 'Alpha_Impl', state: 'UNKNOWN', branch: 'main',
      headSha: 'abc', stagedCount: 1, dirtyCount: 1, untrackedCount: 0,
    }] }]
    w.state.selectedComponentId = 'Alpha'
    w.state.hostActionsStatus = 'ready'
    w.state.hostActions.IMPL = Object.fromEntries(
      ['PULL', 'FETCH', 'CHKOUT', 'COMMIT', 'PUSH'].map(action => [
        action, { action, enabled: true, reason: '', requiresConfirm: false },
      ]),
    )
    await w.runAction('COMMIT')
    w.submitActionDialog({ message: 'local commit' })
    w.acceptConfirmBar()
    for (let attempt = 0; attempt < 20 && w.state.action.pending; attempt++)
      await new Promise(resolve => setImmediate(resolve))

    assert.ok(w.state.toasts.some(toast => toast.text.includes('FETCH 失败')),
      'the user must see that the local action succeeded but fetch failed')
  } finally {
    await server.close()
    delete globalThis.window
  }
})

test('a cached remote snapshot with an error is offline and never invents a fetch time', async () => {
  const snapshot = {
    source: 'local+gitea', workspaceRoot: 'C:\\fixture', error: '远程连接失败',
    generatedAt: '2026-01-01T10:00:00Z', components: [],
    freshness: { localScanAt: '2026-01-01T10:00:00Z', remoteFetchAt: null, localStale: false, remoteStale: false },
  }
  globalThis.window = {
    setTimeout: () => 0,
    __DSH_TEST_BRIDGE__: ({ method }) => method === 'refresh'
      ? { ok: true, data: snapshot }
      : { ok: false, code: 'E_UNKNOWN_METHOD', error: method },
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
    await w.refreshSnapshot()

    assert.equal(w.state.remoteOffline.offline, true)
    assert.equal(w.state.freshness.remoteStale, true)
    assert.equal(w.state.freshness.remoteAt, null)
  } finally {
    await server.close()
    delete globalThis.window
  }
})
