import assert from 'node:assert/strict'
import test from 'node:test'
import { fileURLToPath } from 'node:url'
import vue from '@vitejs/plugin-vue'
import { createSSRApp } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { createServer } from 'vite'

test('backup review remains visible until an explicit per-operation confirmation', async () => {
  const calls = []
  let pending = [{
    id: 'journal-1', action: 'RECLONE', componentId: 'Demo', repoType: 'IMPL',
    localPath: 'C:\\fixture\\Demo_Impl', startedAt: '2026-01-01T00:00:00Z', jobId: 'job-1',
  }]
  globalThis.window = {
    setTimeout: () => 0,
    __DSH_TEST_BRIDGE__: ({ method, params }) => {
      if (method === 'getJobs') return { ok: true, data: { jobs: [], total: 0 } }
      if (method === 'getBackupReviews')
        return { ok: true, data: { items: pending, total: pending.length, nextOffset: null } }
      if (method === 'confirmBackupReview') {
        calls.push(params)
        pending = []
        return { ok: true, data: { reviewed: true } }
      }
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
    const { default: DrawerHost } = await server.ssrLoadModule('/src/components/overlays/DrawerHost.vue')
    const w = useWorkbench()
    w.state.hostLinked = true
    w.state.mockFallback = false
    w.openDrawer('tasks')
    assert.ok(w.state.backupReviews, 'the task center must expose pending backup reviews')
    await until(() => w.state.backupReviews?.status === 'ready')
    const html = await renderToString(createSSRApp(DrawerHost))
    assert.match(html, /待核对备份/)
    assert.match(html, /Demo/)
    assert.match(html, /确认已核对/)
    assert.match(html, /2026-01-01T00:00:00Z/)
    assert.match(html, /journal-1/)

    w.requestBackupReview(w.state.backupReviews.items[0])
    assert.equal(calls.length, 0)
    assert.match(w.state.overlays.confirm.body, /清理/)
    w.closeConfirm()
    assert.equal(calls.length, 0)
    w.requestBackupReview(w.state.backupReviews.items[0])
    w.state.overlays.confirm.onConfirm()
    await until(() => w.state.backupReviews.items.length === 0)
    assert.deepEqual(calls, [{ id: 'journal-1', confirm: true }])
  } finally {
    await server.close()
    delete globalThis.window
  }
})

test('invalid backup-review pagination is reported instead of repeating a page', async () => {
  globalThis.window = {
    setTimeout: () => 0,
    __DSH_TEST_BRIDGE__: ({ method }) => {
      if (method === 'getJobs') return { ok: true, data: { jobs: [], total: 0 } }
      if (method === 'getBackupReviews') return { ok: true, data: {
        items: [{ id: 'one', action: 'SYNC', componentId: null, repoType: null,
          localPath: null, startedAt: '', jobId: null }],
        total: 60, nextOffset: 0,
      } }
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
    const { default: DrawerHost } = await server.ssrLoadModule('/src/components/overlays/DrawerHost.vue')
    const w = useWorkbench()
    w.state.hostLinked = true
    w.state.mockFallback = false
    w.openDrawer('tasks')
    await until(() => ['ready', 'error'].includes(w.state.backupReviews.status))
    assert.equal(w.state.backupReviews.status, 'error')
    assert.match(await renderToString(createSSRApp(DrawerHost)), /无法读取待核对备份/)
  } finally {
    await server.close()
    delete globalThis.window
  }
})

test('refreshing the task center discovers newly pending backup reviews', async () => {
  let pending = []
  globalThis.window = {
    setTimeout: () => 0,
    __DSH_TEST_BRIDGE__: ({ method }) => {
      if (method === 'getJobs') return { ok: true, data: { jobs: [], total: 0 } }
      if (method === 'getBackupReviews')
        return { ok: true, data: { items: pending, total: pending.length, nextOffset: null } }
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
    w.openDrawer('tasks')
    await until(() => w.state.backupReviews.status === 'ready')
    pending = [{ id: 'later', action: 'RECLONE', componentId: 'Demo', repoType: 'IMPL',
      localPath: 'C:\\fixture\\Demo_Impl', startedAt: '', jobId: null }]
    await w.refreshTaskCenter()
    assert.equal(w.state.backupReviews.items[0]?.id, 'later')
  } finally {
    await server.close()
    delete globalThis.window
  }
})

test('backup-review navigation follows host-sized pages even for a short list', async () => {
  const pending = ['one', 'two', 'three'].map(id => ({
    id, action: 'RECLONE', componentId: 'Demo', repoType: 'IMPL',
    localPath: 'C:\\fixture\\Demo_Impl', startedAt: '', jobId: null,
  }))
  globalThis.window = {
    setTimeout: () => 0,
    __DSH_TEST_BRIDGE__: ({ method, params }) => {
      if (method === 'getJobs') return { ok: true, data: { jobs: [], total: 0 } }
      if (method === 'getBackupReviews') {
        const offset = params.offset ?? 0
        return { ok: true, data: {
          items: pending.slice(offset, offset + 1), total: pending.length,
          nextOffset: offset + 1 < pending.length ? offset + 1 : null,
        } }
      }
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
    const { default: DrawerHost } = await server.ssrLoadModule('/src/components/overlays/DrawerHost.vue')
    const w = useWorkbench()
    w.state.hostLinked = true
    w.state.mockFallback = false
    w.openDrawer('tasks')
    await until(() => w.state.backupReviews.status === 'ready')
    assert.match(await renderToString(createSSRApp(DrawerHost)), /待核对备份分页/)
    await w.nextBackupReviewsPage()
    await w.nextBackupReviewsPage()
    assert.equal(w.state.backupReviews.items[0].id, 'three')
    await w.previousBackupReviewsPage()
    assert.equal(w.state.backupReviews.items[0].id, 'two')
  } finally {
    await server.close()
    delete globalThis.window
  }
})

test('interrupted retry asks for review before sending explicit confirmation', async () => {
  const calls = []
  globalThis.window = {
    setTimeout: () => 0,
    __DSH_TEST_BRIDGE__: ({ method, params }) => {
      if (method === 'getJobs') return { ok: true, data: { jobs: [] } }
      assert.equal(method, 'retryFailed')
      calls.push(params)
      if (!params.confirmUnknown) {
        return { ok: false, code: 'E_CONFIRM_REQUIRED', error: '执行结果未知，请先人工核对' }
      }
      return { ok: true, data: { jobId: 'retry-job', accepted: true, retried: 1 } }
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

    await w.retryFailed('interrupted-job')
    assert.ok(w.state.overlays.confirm)
    assert.match(w.state.overlays.confirm.body, /核对/)
    assert.equal(calls.length, 1)
    assert.notEqual(calls[0].confirmUnknown, true)

    w.closeConfirm()
    assert.equal(calls.length, 1)
    await w.retryFailed('interrupted-job')
    w.state.overlays.confirm.onConfirm()
    await new Promise(setImmediate)
    assert.equal(calls.length, 3)
    assert.deepEqual(calls[2], { jobId: 'interrupted-job', confirmUnknown: true })
  } finally {
    await server.close()
    delete globalThis.window
  }
})

test('retrying from a paged history opens the newly accepted active job', async () => {
  let submitted = false
  const finished = fixtureJob('old-job', 'INTERRUPTED')
  const running = fixtureJob('retry-job', 'RUNNING')
  globalThis.window = {
    setTimeout: () => 0,
    __DSH_TEST_BRIDGE__: ({ method, params }) => {
      if (method === 'retryFailed') {
        submitted = true
        return { ok: true, data: { jobId: running.id, accepted: true, retried: 1 } }
      }
      if (method === 'getJobs') {
        const jobs = params.segment === 'history' ? [finished] : submitted ? [running] : []
        return { ok: true, data: {
          jobs, total: jobs.length, nextOffset: null, activeTotal: submitted ? 1 : 0, historyTotal: 1,
        } }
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
    w.setTasksSegment('history')
    await until(() => w.historyJobs().length === 1)

    await w.retryFailed('old-job', true)
    await until(() => w.activeJobs().some(item => item.id === 'retry-job'))
    assert.equal(w.state.tasksSegment, 'active')
    assert.equal(w.state.currentJobId, 'retry-job')
  } finally {
    await server.close()
    delete globalThis.window
  }
})

function fixtureJob(id, state) {
  return {
    id, kind: 'FETCH', state, total: 1, ok: 0, failed: 0, skipped: 0,
    createdAt: '2026-01-01T00:00:00Z', startedAt: '2026-01-01T00:00:00Z',
    finishedAt: state === 'RUNNING' ? null : '2026-01-01T00:00:01Z',
    cancellable: state === 'RUNNING', items: [],
  }
}

async function until(condition) {
  const deadline = Date.now() + 2000
  while (!condition() && Date.now() < deadline) await new Promise(resolve => setTimeout(resolve, 10))
  assert.ok(condition(), 'retry result did not load')
}

test('CREATE undo reports a submitted job rather than claiming the branch was already removed', async () => {
  const pending = { ...fixtureJob('undo-job', 'RUNNING'), kind: 'CREATE_UNDO' }
  globalThis.window = {
    setTimeout: () => 0,
    __DSH_TEST_BRIDGE__: ({ method, params }) => {
      if (method === 'undoCreate') return { ok: true, data: { jobId: pending.id, accepted: true, total: 1 } }
      if (method === 'getJobs') {
        const jobs = params.segment === 'active' ? [pending] : []
        return { ok: true, data: { jobs, total: jobs.length, nextOffset: null, activeTotal: 1, historyTotal: 0 } }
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
    await w.undoCreate('original-create')
    assert.ok(w.state.toasts.every(toast => !/已撤销.*创建的分支/.test(toast.text)))
    assert.ok(w.state.toasts.some(toast => /已提交/.test(toast.text)))
    assert.equal(w.state.tasksSegment, 'active')
    assert.equal(w.state.currentJobId, 'undo-job')
    assert.equal(w.activeJobs()[0]?.id, 'undo-job')
  } finally {
    await server.close()
    delete globalThis.window
  }
})

test('canceling an immediately finalized job opens its history result', async () => {
  let canceled = false
  globalThis.window = {
    setTimeout: () => 0,
    __DSH_TEST_BRIDGE__: ({ method, params }) => {
      if (method === 'cancelJob') {
        canceled = true
        return { ok: true, data: { jobId: 'cancel-job', state: 'CANCELED' } }
      }
      if (method === 'getJobs') {
        const jobs = canceled
          ? params.segment === 'history' ? [fixtureJob('cancel-job', 'CANCELED')] : []
          : params.segment === 'active' ? [fixtureJob('cancel-job', 'RUNNING')] : []
        return { ok: true, data: {
          jobs, total: jobs.length, nextOffset: null, activeTotal: canceled ? 0 : 1, historyTotal: canceled ? 1 : 0,
        } }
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
    await w.loadJobsPage(0)
    await w.cancelJob('cancel-job')
    assert.equal(w.state.tasksSegment, 'history')
    assert.equal(w.state.currentJobId, 'cancel-job')
    assert.equal(w.historyJobs()[0]?.id, 'cancel-job')
    await new Promise(resolve => setTimeout(resolve, 500))
  } finally {
    await server.close()
    delete globalThis.window
  }
})
