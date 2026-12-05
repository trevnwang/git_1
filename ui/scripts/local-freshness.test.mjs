import assert from 'node:assert/strict'
import test from 'node:test'
import { fileURLToPath } from 'node:url'
import { createServer } from 'vite'
import { createRenderer, ssrContextKey } from 'vue'
import vue from '@vitejs/plugin-vue'

test('published local changes and stale status update the mounted workbench without manual refresh', async () => {
  let version = 1
  let pageSession = null
  let nextSession = 0
  let pauseNextProbe = null
  const calls = []
  const intervals = []
  globalThis.window = {
    setInterval: (callback, milliseconds) => {
      const timer = { callback, milliseconds, cleared: false }
      intervals.push(timer)
      return timer
    },
    clearInterval: timer => { timer.cleared = true },
    setTimeout: () => 0,
    addEventListener: () => {},
    removeEventListener: () => {},
    __DSH_TEST_BRIDGE__: ({ method, params }) => {
      calls.push({ method, params })
      if (method === 'getSnapshotPage') {
        if (!params.snapshotId) {
          pageSession = { id: `session-${++nextSession}`, version, nextOffset: 0, complete: false }
        } else if (params.snapshotId !== pageSession?.id || params.offset !== pageSession.nextOffset) {
          return { ok: false, code: 'E_CONCURRENT_CHANGE', error: 'snapshot page session invalidated' }
        }
        const pageVersion = pageSession.version
        const components = [{
          componentId: 'Demo',
          aggregateState: pageVersion === 1 ? 'SYNCED' : 'UNKNOWN',
          severityRank: 1,
          branch: 'main',
          mixedBranch: false,
          flags: [],
          repos: [{
            repoType: 'IMPL', state: pageVersion === 1 ? 'SYNCED' : 'UNKNOWN',
            headSha: 'abc', branch: 'main', dirtyCount: pageVersion - 1,
            untrackedCount: 0, isLocal: true, localPath: 'C:\\workspace\\Demo_Impl',
            isStale: pageVersion > 1, flags: [],
          }],
        }]
        const offset = params.offset ?? 0
        const page = components.slice(offset, offset + params.limit)
        const end = offset + page.length
        pageSession.nextOffset = end
        pageSession.complete = end === components.length
        const result = { ok: true, data: {
          snapshotId: pageSession.id, offset, total: components.length,
          nextOffset: end < components.length ? end : null,
          snapshot: {
            source: 'local', workspaceRoot: 'C:\\workspace', error: null,
            generatedAt: `version-${pageVersion}`, components: page,
            freshness: { localScanAt: '2026-01-01T00:00:00Z', remoteFetchAt: null, localStale: pageVersion > 1, remoteStale: true },
          },
        } }
        if (params.limit === 1 && pauseNextProbe) {
          const pause = pauseNextProbe
          pauseNextProbe = null
          return new Promise(resolve => {
            pause.release = () => resolve(result)
            pause.started()
          })
        }
        return result
      }
      if (method === 'completeSnapshotPages') {
        if (!pageSession?.complete || params.snapshotId !== pageSession.id)
          return { ok: false, code: 'E_CONCURRENT_CHANGE', error: 'snapshot page session invalidated' }
        pageSession = null
        return { ok: true, data: { completed: true } }
      }
      if (method === 'getJobs') return { ok: true, data: { jobs: [] } }
      if (method === 'getConfig') return { ok: true, data: { workspaceRoot: 'C:\\workspace' } }
      if (method === 'getHostInfo') return { ok: true, data: { appVersion: 'test', webView2Version: 'test' } }
      return { ok: false, code: 'E_UNKNOWN_METHOD', error: method }
    },
  }

  const server = await createServer({
    root: fileURLToPath(new URL('..', import.meta.url)),
    configFile: false,
    plugins: [vue()],
    server: { middlewareMode: true },
    appType: 'custom',
    logLevel: 'silent',
  })

  try {
    const { useWorkbench } = await server.ssrLoadModule('/src/stores/workbench.ts')
    const workbench = useWorkbench()
    const component = (await server.ssrLoadModule('/src/App.vue')).default
    component.render = () => null
    const renderer = createRenderer({
      insert() {}, remove() {}, createElement: () => ({}), createText: () => ({}),
      createComment: () => ({}), setText() {}, setElementText() {},
      parentNode: () => null, nextSibling: () => null, patchProp() {},
    })
    const app = renderer.createApp(component)
    app.provide(ssrContextKey, {})
    app.mount({})
    let appClock
    try {
      await until(() => workbench.state.booted && workbench.state.generatedAt === 'version-1')
      appClock = intervals.find(timer => timer.milliseconds === 1_000)
      assert.ok(appClock)

      const before = calls.length
      appClock.callback()
      await until(() => calls.slice(before).some(call => call.method === 'getSnapshotPage'))
      const unchanged = calls.slice(before)
      assert.equal(unchanged.filter(call => call.method === 'getSnapshotPage').length, 1)
      assert.equal(unchanged.find(call => call.method === 'getSnapshotPage').params.limit, 1)
      assert.equal(unchanged.some(call => call.method === 'completeSnapshotPages'), false)

      await until(() => workbench.state.trees.IMPL.status === 'ready')
      workbench.state.trees.IMPL.expanded.add('src')
      workbench.state.selectedPath = 'tracked.txt'
      workbench.state.tab = 'commits'
      version = 2
      appClock.callback()
      await until(() => workbench.state.generatedAt === 'version-2')
      assert.equal(workbench.state.components[0].dirtyTotal, 1)
      assert.equal(workbench.state.freshness.localStale, true)
      assert.equal(workbench.state.selectedComponentId, 'Demo')
      assert.equal(workbench.state.selectedPath, 'tracked.txt')
      assert.equal(workbench.state.tab, 'commits')
      await until(() => workbench.state.trees.IMPL.status === 'ready')
      assert.equal(workbench.state.trees.IMPL.expanded.has('src'), true)

      version = 3
      let markStarted
      const started = new Promise(resolve => { markStarted = resolve })
      const paused = { started: markStarted, release: undefined }
      pauseNextProbe = paused
      appClock.callback()
      await started
      const beforeManual = calls.length
      const manual = workbench.refresh()
      try {
        await new Promise(resolve => setTimeout(resolve, 30))
        assert.equal(calls.slice(beforeManual).some(call => call.method === 'getSnapshotPage'), false)
      } finally {
        paused.release?.()
      }
      await manual
      assert.equal(workbench.state.generatedAt, 'version-3')
      assert.equal(workbench.state.refreshing, false)
    } finally {
      app.unmount()
      if (appClock) assert.equal(appClock.cleared, true)
    }
  } finally {
    await server.close()
    delete globalThis.window
  }
})

test('stale events hide old green states until a newer snapshot is applied', async () => {
  let handler
  let releaseRefresh
  let releaseDetail
  let delayDetail = false
  let session = 0
  const repo = {
    repoType: 'IMPL', repoName: 'Demo_Impl', state: 'SYNCED', branch: 'main',
    isLocal: true, localPath: 'C:\\workspace\\Demo_Impl', isStale: false, flags: [],
  }
  const component = {
    componentId: 'Demo', aggregateState: 'SYNCED', severityRank: 10,
    branch: 'main', mixedBranch: false, flags: [], repos: [repo],
  }
  const behind = {
    componentId: 'Other', aggregateState: 'BEHIND', severityRank: 6,
    repos: [{ ...repo, repoName: 'Other_Impl', state: 'BEHIND' }],
  }
  const page = generatedAt => ({ ok: true, data: {
    snapshotId: `session-${++session}`, offset: 0, total: 2, nextOffset: null,
    snapshot: {
      source: 'local', workspaceRoot: 'C:\\workspace', generatedAt, components: [component, behind],
      freshness: { localScanAt: generatedAt, remoteFetchAt: null, localStale: false, remoteStale: true },
    },
  } })
  globalThis.window = {
    setInterval: () => 1,
    clearInterval: () => {},
    setTimeout: () => 0,
    chrome: { webview: {
      postMessage() {},
      addEventListener: (_, listener) => { handler = listener },
      removeEventListener: (_, listener) => { if (handler === listener) handler = undefined },
    } },
    __DSH_TEST_BRIDGE__: ({ method, params }) => {
      if (method === 'getSnapshotPage') {
        if (params.refresh) return new Promise(resolve => { releaseRefresh = resolve })
        return page('2026-01-01T00:00:01.0000000+00:00')
      }
      if (method === 'completeSnapshotPages') return { ok: true, data: { completed: true } }
      if (method === 'getJobs') return { ok: true, data: { jobs: [] } }
      if (method === 'getRepoTree') return { ok: true, data: { entries: [] } }
      if (method === 'getRepoDetail') {
        const result = { ok: true, data: { repo, commits: { total: 0, items: [] } } }
        if (delayDetail) {
          delayDetail = false
          return new Promise(resolve => { releaseDetail = () => resolve(result) })
        }
        return result
      }
      if (method === 'getComponentDetail') return { ok: true, data: component }
      if (method === 'getNotifications') return { ok: true, data: { items: [], total: 0, unread: 0 } }
      if (method === 'getConfig') return { ok: true, data: { workspaceRoot: 'C:\\workspace' } }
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
    const workbench = useWorkbench()
    await workbench.init()
    assert.equal(workbench.state.freshness.localStale, false)
    await until(() => workbench.state.detailStatus === 'ready')
    workbench.openComponentDrawer('Demo')
    await until(() => workbench.state.componentDetail.status === 'ready')
    assert.equal(workbench.state.components[0].state, 'SYNCED')
    assert.equal(workbench.state.detail.repo.state, 'SYNCED')
    assert.equal(workbench.state.componentDetail.component.state, 'SYNCED')

    const first = workbench.refresh()
    await until(() => typeof releaseRefresh === 'function')
    delayDetail = true
    const delayedDetail = workbench.loadDetail()
    await until(() => typeof releaseDetail === 'function')
    handler({ data: { event: 'LOCAL_FRESHNESS_STALE', generatedAt: '2026-01-01T00:00:02.0000000+00:00' } })
    assert.equal(workbench.state.refreshing, true)
    assert.equal(workbench.state.freshness.localStale, true)
    assert.equal(workbench.state.components[0].state, 'UNKNOWN')
    assert.equal(workbench.state.components[0].repos.find(item => item.repoType === 'IMPL').state, 'UNKNOWN')
    assert.equal(workbench.state.detail.repo.state, 'UNKNOWN')
    assert.equal(workbench.state.componentDetail.component.state, 'UNKNOWN')
    assert.equal(workbench.state.components[1].state, 'BEHIND')
    assert.equal(workbench.state.components[1].repos.find(item => item.repoType === 'IMPL').isStale, true)
    releaseDetail()
    releaseDetail = undefined
    await delayedDetail
    assert.equal(workbench.state.detail.repo.state, 'UNKNOWN')
    await workbench.loadComponentDetail('Demo')
    assert.equal(workbench.state.componentDetail.component.state, 'UNKNOWN')

    releaseRefresh(page('2026-01-01T00:00:01.5000000+00:00'))
    releaseRefresh = undefined
    await first
    assert.equal(workbench.state.freshness.localStale, true)
    assert.equal(workbench.state.components[0].state, 'UNKNOWN')
    assert.equal(workbench.state.detail.repo.state, 'UNKNOWN')

    const second = workbench.refresh()
    await until(() => typeof releaseRefresh === 'function')
    releaseRefresh(page('2026-01-01T00:00:03.0000000+00:00'))
    releaseRefresh = undefined
    await second
    assert.equal(workbench.state.freshness.localStale, false)
    assert.equal(workbench.state.components[0].state, 'SYNCED')
    await until(() => workbench.state.componentDetail.component?.state === 'SYNCED')
    assert.equal(workbench.state.detail.repo.state, 'SYNCED')

    const third = workbench.refresh()
    await until(() => typeof releaseRefresh === 'function')
    handler({ data: { event: 'LOCAL_FRESHNESS_STALE', generatedAt: '2026-01-01T00:00:02.0000000+00:00' } })
    assert.equal(workbench.state.freshness.localStale, false)
    handler({ data: { event: 'LOCAL_FRESHNESS_STALE', generatedAt: '2026-01-01T00:00:04.0000000+00:00' } })
    assert.equal(workbench.state.freshness.localStale, true)
    releaseRefresh(page('2026-01-01T00:00:05.0000000+00:00'))
    releaseRefresh = undefined
    await third
    assert.equal(workbench.state.freshness.localStale, false)
  } finally {
    releaseDetail?.()
    releaseRefresh?.(page('2026-01-01T00:00:06.0000000+00:00'))
    await server.close()
    delete globalThis.window
  }
})

test('a stale event received during initial loading is not overwritten by an older snapshot', async () => {
  let handler
  let releaseInitial
  globalThis.window = {
    setInterval: () => 1,
    clearInterval: () => {},
    setTimeout: () => 0,
    chrome: { webview: {
      postMessage() {},
      addEventListener: (_, listener) => { handler = listener },
      removeEventListener: () => {},
    } },
    __DSH_TEST_BRIDGE__: ({ method }) => {
      if (method === 'getSnapshotPage') return new Promise(resolve => { releaseInitial = resolve })
      if (method === 'completeSnapshotPages') return { ok: true, data: { completed: true } }
      if (method === 'getJobs') return { ok: true, data: { jobs: [] } }
      if (method === 'getNotifications') return { ok: true, data: { items: [], total: 0, unread: 0 } }
      if (method === 'getConfig') return { ok: true, data: { workspaceRoot: 'C:\\workspace' } }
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

  const olderSnapshot = { ok: true, data: {
    snapshotId: 'initial', offset: 0, total: 1, nextOffset: null,
    snapshot: {
      source: 'local', workspaceRoot: 'C:\\workspace', generatedAt: '2026-01-01T00:00:01.0000000+00:00',
      components: [{
        componentId: 'Demo', aggregateState: 'SYNCED', severityRank: 14,
        repos: [{ repoType: 'IMPL', state: 'SYNCED', isLocal: true }],
      }],
      freshness: { localStale: false, remoteStale: true },
    },
  } }

  try {
    const { useWorkbench } = await server.ssrLoadModule('/src/stores/workbench.ts')
    const workbench = useWorkbench()
    const initial = workbench.init()
    await until(() => typeof releaseInitial === 'function')
    handler({ data: { event: 'LOCAL_FRESHNESS_STALE', generatedAt: '2026-01-01T00:00:02.0000000+00:00' } })
    releaseInitial(olderSnapshot)
    releaseInitial = undefined
    await initial
    assert.equal(workbench.state.freshness.localStale, true)
    assert.equal(workbench.state.components[0].state, 'UNKNOWN')
    assert.equal(workbench.state.components[0].repos.find(item => item.repoType === 'IMPL').state, 'UNKNOWN')
  } finally {
    releaseInitial?.(olderSnapshot)
    await server.close()
    delete globalThis.window
  }
})

async function until(condition) {
  const deadline = Date.now() + 2000
  while (!condition() && Date.now() < deadline) await new Promise(resolve => setTimeout(resolve, 10))
  assert.ok(condition(), 'workbench did not observe the published snapshot')
}
