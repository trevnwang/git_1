import assert from 'node:assert/strict'
import test from 'node:test'
import { fileURLToPath } from 'node:url'
import vue from '@vitejs/plugin-vue'
import { createSSRApp } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { createServer } from 'vite'

test('batch pull requires explicit per-repository choices before submitting', async () => {
  const calls = []
  const rows = [
    { componentId: 'Alpha', repoType: 'DESIGN', repoName: 'Alpha_Design', branch: 'main',
      localHead: 'aaaa', remoteHead: 'bbbb', state: 'DIVERGED', errorCode: null, message: null },
    { componentId: 'Beta', repoType: 'IMPL', repoName: 'Beta_Impl', branch: 'main',
      localHead: 'cccc', remoteHead: 'dddd', state: 'DIVERGED', errorCode: null, message: null },
  ]
  globalThis.window = {
    setTimeout: () => 0,
    __DSH_TEST_BRIDGE__: ({ method, params }) => {
      calls.push({ method, params })
      if (method === 'beginPullReview') return { ok: true, data: { reviewId: 'plan-1' } }
      if (method === 'getPullReview') {
        const offset = params.offset ?? 0
        return { ok: true, data: {
          status: 'READY', completed: 2, targetTotal: 2, items: rows.slice(offset, offset + 1),
          total: 2, nextOffset: offset === 0 ? 1 : null, message: null,
        } }
      }
      if (method === 'setPullReviewChoices') return { ok: true, data: { saved: true } }
      if (method === 'executePullReview') return { ok: true, data: {
        jobId: 'pull-job', accepted: true, total: 2, skipped: 0,
      } }
      if (method === 'getJobs') return { ok: true, data: {
        jobs: [], total: 0, nextOffset: null, activeTotal: 0, historyTotal: 0,
      } }
      if (method === 'getBackupReviews') return { ok: true, data: { items: [], total: 0, nextOffset: null } }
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
    assert.equal(typeof w.beginPullReview, 'function', 'PULL must begin with a review')
    await w.beginPullReview({ componentIds: ['Alpha', 'Beta'] })
    assert.equal(w.state.pullReview.status, 'ready')
    assert.deepEqual(w.state.pullReview.items.map(row => row.componentId), ['Alpha', 'Beta'])

    await w.submitPullReview()
    assert.equal(calls.filter(call => call.method === 'executePullReview').length, 0)
    w.applyPullStrategyToAll('MERGE')
    w.choosePullStrategy('Beta', 'IMPL', 'REBASE')
    await w.submitPullReview()

    assert.deepEqual(calls.filter(call => call.method === 'setPullReviewChoices').flatMap(call => call.params.decisions), [
      { componentId: 'Alpha', repoType: 'DESIGN', strategy: 'MERGE' },
      { componentId: 'Beta', repoType: 'IMPL', strategy: 'REBASE' },
    ])
    assert.equal(calls.filter(call => call.method === 'executePullReview').length, 1)
  } finally {
    await server.close()
    delete globalThis.window
  }
})

test('pull review displays divergent repositories and stopping never submits a pull', async () => {
  const methods = []
  globalThis.window = {
    setTimeout: () => 0,
    __DSH_TEST_BRIDGE__: ({ method }) => {
      methods.push(method)
      if (method === 'beginPullReview') return { ok: true, data: { reviewId: 'plan-2' } }
      if (method === 'getPullReview') return { ok: true, data: {
        status: 'READY', completed: 1, targetTotal: 1, total: 1, nextOffset: null, message: null,
        items: [{ componentId: 'Alpha', repoType: 'DESIGN', repoName: 'Alpha_Design', branch: 'main',
          localHead: 'aaaa', remoteHead: 'bbbb', state: 'DIVERGED', errorCode: null, message: null }],
      } }
      if (method === 'cancelPullReview') return { ok: true, data: { canceled: true } }
      return { ok: false, code: 'E_UNKNOWN_METHOD', error: method }
    },
  }
  const server = await createServer({
    root: fileURLToPath(new URL('..', import.meta.url)),
    configFile: false,
    plugins: [vue()],
    logLevel: 'silent',
    server: { middlewareMode: true },
    appType: 'custom',
  })
  try {
    const { useWorkbench } = await server.ssrLoadModule('/src/stores/workbench.ts')
    const { default: App } = await server.ssrLoadModule('/src/App.vue')
    const w = useWorkbench()
    w.state.hostLinked = true
    w.state.mockFallback = false
    await w.beginPullReview({ componentIds: ['Alpha'] })
    const html = await renderToString(createSSRApp(App))
    assert.match(html, /Alpha_Design/)
    assert.match(html, /全部 Merge/)
    assert.match(html, /全部 Rebase/)
    assert.match(html, /停止 PULL/)
    await w.cancelPullReview()
    assert.equal(w.state.pullReview.status, 'idle')
    assert.ok(methods.includes('cancelPullReview'))
    assert.ok(!methods.includes('executePullReview'))
  } finally {
    await server.close()
    delete globalThis.window
  }
})

test('an incomplete preflight cannot start a pull even if Host says READY', async () => {
  const methods = []
  globalThis.window = {
    setTimeout: () => 0,
    __DSH_TEST_BRIDGE__: ({ method }) => {
      methods.push(method)
      if (method === 'beginPullReview') return { ok: true, data: { reviewId: 'incomplete-plan' } }
      if (method === 'getPullReview') return { ok: true, data: {
        status: 'READY', completed: 1, targetTotal: 2, total: 0, items: [], nextOffset: null, message: null,
      } }
      if (method === 'executePullReview') return { ok: true, data: {
        jobId: 'unsafe-job', accepted: true, total: 2, skipped: 0,
      } }
      if (method === 'getJobs') return { ok: true, data: {
        jobs: [], total: 0, nextOffset: null, activeTotal: 0, historyTotal: 0,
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
    await w.beginPullReview({ componentIds: ['Alpha', 'Beta'] })
    assert.equal(w.state.pullReview.status, 'error')
    assert.ok(!methods.includes('executePullReview'))
  } finally {
    await server.close()
    delete globalThis.window
  }
})

test('an uncertain submission is not presented as a stopped pull', async () => {
  const methods = []
  globalThis.window = {
    setTimeout: () => 0,
    __DSH_TEST_BRIDGE__: ({ method }) => {
      methods.push(method)
      if (method === 'beginPullReview') return { ok: true, data: { reviewId: 'uncertain-plan' } }
      if (method === 'getPullReview') return { ok: true, data: {
        status: 'READY', completed: 1, targetTotal: 1, total: 1, nextOffset: null, message: null,
        items: [{ componentId: 'Alpha', repoType: 'IMPL', repoName: 'Alpha_Impl', branch: 'main',
          localHead: 'aaaa', remoteHead: 'bbbb', state: 'DIVERGED', errorCode: null, message: null }],
      } }
      if (method === 'setPullReviewChoices') return { ok: true, data: { saved: true } }
      if (method === 'executePullReview') return { ok: false, code: 'E_TIMEOUT', error: '响应超时' }
      if (method === 'cancelPullReview') return { ok: true, data: { canceled: true } }
      if (method === 'getJobs') return { ok: true, data: {
        jobs: [], total: 0, nextOffset: null, activeTotal: 0, historyTotal: 0,
      } }
      if (method === 'getBackupReviews') return { ok: true, data: { items: [], total: 0, nextOffset: null } }
      return { ok: false, code: 'E_UNKNOWN_METHOD', error: method }
    },
  }
  const server = await createServer({
    root: fileURLToPath(new URL('..', import.meta.url)),
    configFile: false,
    plugins: [vue()],
    logLevel: 'silent',
    server: { middlewareMode: true },
    appType: 'custom',
  })
  try {
    const { useWorkbench } = await server.ssrLoadModule('/src/stores/workbench.ts')
    const { default: App } = await server.ssrLoadModule('/src/App.vue')
    const w = useWorkbench()
    w.state.hostLinked = true
    w.state.mockFallback = false
    await w.beginPullReview({ componentIds: ['Alpha'] })
    w.choosePullStrategy('Alpha', 'IMPL', 'MERGE')
    await w.submitPullReview()
    const html = await renderToString(createSSRApp(App))
    assert.ok(html.includes('关闭并查看任务'))
    assert.ok(!html.includes('停止 PULL'))
    await w.cancelPullReview()
    assert.ok(!methods.includes('cancelPullReview'))
    assert.equal(w.state.overlays.drawer, 'tasks')
  } finally {
    await server.close()
    delete globalThis.window
  }
})

test('offline state disables network-dependent pull and sync but keeps local actions available', async () => {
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
    w.state.components = [{ id: 'Alpha', repos: [
      { repoType: 'IMPL', state: 'SYNCED', headSha: 'abc', stagedCount: 1 },
    ] }]
    w.state.selectedComponentId = 'Alpha'
    w.state.selectMode = true
    w.state.checkedIds = ['Alpha']
    w.state.hostActionsStatus = 'ready'
    w.state.hostActions.IMPL = Object.fromEntries(
      ['PULL', 'FETCH', 'CHKOUT', 'COMMIT', 'PUSH'].map(action => [
        action, { action, enabled: true, reason: '', requiresConfirm: false },
      ]),
    )
    w.state.remoteOffline = { offline: true, reason: '远端不可达' }

    assert.equal(w.availability().PULL.enabled, false)
    assert.match(w.availability().PULL.reason, /离线/)
    assert.equal(w.availability().FETCH.enabled, false)
    assert.equal(w.availability().CHKOUT.enabled, true)
    assert.equal(w.availability().COMMIT.enabled, true)
    for (const action of ['PULL', 'SYNC', 'FETCH']) {
      assert.equal(w.batchActionState(action).enabled, false)
      assert.match(w.batchActionState(action).title, /离线/)
    }
    assert.equal(w.batchActionState('DELETE').enabled, true)
  } finally {
    await server.close()
  }
})
