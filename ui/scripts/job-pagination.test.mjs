import assert from 'node:assert/strict'
import test from 'node:test'
import { fileURLToPath } from 'node:url'
import vue from '@vitejs/plugin-vue'
import { createSSRApp } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { createServer } from 'vite'

test('task center can browse over 200 interrupted and active jobs with global counts', async () => {
  const active = Array.from({ length: 3 }, (_, index) => job(`active-${index}`, 'RUNNING'))
  const history = Array.from({ length: 205 }, (_, index) => job(`history-${index + 1}`, 'INTERRUPTED'))
  const calls = []
  globalThis.window = {
    setTimeout: () => 0,
    __DSH_TEST_BRIDGE__: ({ method, params }) => {
      calls.push({ method, params })
      if (method !== 'getJobs') return { ok: false, code: 'E_UNKNOWN_METHOD', error: method }
      const source = params.segment === 'active' ? active
        : params.segment === 'history' ? history : [...active, ...history]
      const offset = params.offset ?? 0
      const items = source.slice(offset, offset + params.limit)
      const next = offset + items.length
      return { ok: true, data: {
        jobs: items,
        total: source.length,
        nextOffset: next < source.length ? next : null,
        activeTotal: active.length,
        historyTotal: history.length,
      } }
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
    const w = useWorkbench()
    w.state.hostLinked = true
    w.state.mockFallback = false
    w.openDrawer('tasks')
    await until(() => w.state.jobsStatus === 'ready')
    assert.equal(calls.find(call => call.method === 'getJobs').params.segment, 'active')
    assert.equal(w.activeJobs().length, 3)
    assert.equal(w.state.taskCount, 3)

    w.setTasksSegment('history')
    await until(() => w.state.jobs.some(item => item.id === 'history-1'))
    assert.equal(w.state.taskCount, 3)
    await w.loadJobsPage(200)
    assert.deepEqual(w.historyJobs().map(item => item.id),
      ['history-201', 'history-202', 'history-203', 'history-204', 'history-205'])
    assert.equal(w.state.taskCount, 3)
    assert.equal(calls.at(-1).params.offset, 200)
    assert.equal(calls.at(-1).params.segment, 'history')

    const { default: DrawerHost } = await server.ssrLoadModule('/src/components/overlays/DrawerHost.vue')
    const html = await renderToString(createSSRApp(DrawerHost))
    assert.match(html, /data-testid="task-summary"[^>]*>进行中 3 · 历史 205/)
    assert.match(html, /data-testid="task-page-previous"/)
    assert.match(html, /data-testid="task-page-next"[^>]*disabled/)
    assert.match(html, /201.{1,10}205.{1,10}205/)
    assert.match(html, /data-job-id="history-205"/)

    active.push(...Array.from({ length: 202 }, (_, index) => job(`active-${index + 3}`, 'RUNNING')))
    w.setTasksSegment('active')
    await until(() => w.state.jobsTotal === 205 && !w.state.jobsLoading)
    for (let offset = 50; offset <= 200; offset += 50) {
      w.nextJobsPage()
      await until(() => w.state.jobsOffset === offset && !w.state.jobsLoading)
    }
    assert.equal(w.activeJobs().length, 5)
    assert.equal(w.activeJobs().at(-1).id, 'active-204')
    assert.equal(w.state.taskCount, 205)
  } finally {
    await server.close()
    delete globalThis.window
  }
})

test('task center adapts to the bridge response limit and can return to prior pages', async () => {
  const history = Array.from({ length: 11 }, (_, index) => {
    const entry = job(`large-${index}`, 'INTERRUPTED')
    return {
      ...entry,
      total: 800,
      items: Array.from({ length: 800 }, (_, itemIndex) => ({
        ...entry.items[0],
        componentId: `component-${index}-${itemIndex}`,
        message: 'x'.repeat(500),
      })),
    }
  })
  const calls = []
  globalThis.window = {
    setTimeout: () => 0,
    __DSH_TEST_BRIDGE__: ({ method, params }) => {
      if (method !== 'getJobs') return { ok: false, code: 'E_UNKNOWN_METHOD', error: method }
      calls.push({ ...params })
      const offset = params.offset ?? 0
      const items = history.slice(offset, offset + params.limit)
      const next = offset + items.length
      const reply = { ok: true, data: {
        jobs: items, total: history.length, nextOffset: next < history.length ? next : null,
        activeTotal: 0, historyTotal: history.length,
      } }
      return JSON.stringify(reply).length > 2 * 1024 * 1024
        ? { ok: false, code: 'E_RESPONSE_TOO_LARGE', error: '应答超过大小上限' }
        : reply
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
    await until(() => w.state.jobsStatus === 'ready' || w.state.jobsStatus === 'error')
    assert.equal(w.state.jobsStatus, 'ready', w.state.jobsError)
    assert.ok(calls.some(call => call.limit < 50), 'the page size must shrink after an oversized reply')

    const first = w.historyJobs().map(item => item.id)
    const secondOffset = w.state.jobsNextOffset
    assert.ok(secondOffset)
    w.nextJobsPage()
    await until(() => w.state.jobsOffset === secondOffset && !w.state.jobsLoading)
    const second = w.historyJobs().map(item => item.id)
    const thirdOffset = w.state.jobsNextOffset
    assert.ok(thirdOffset)
    w.nextJobsPage()
    await until(() => w.state.jobsOffset === thirdOffset && !w.state.jobsLoading)

    w.previousJobsPage()
    await until(() => w.state.jobsOffset === secondOffset && !w.state.jobsLoading)
    assert.deepEqual(w.historyJobs().map(item => item.id), second)
    w.previousJobsPage()
    await until(() => w.state.jobsOffset === 0 && !w.state.jobsLoading)
    assert.deepEqual(w.historyJobs().map(item => item.id), first)
  } finally {
    await server.close()
    delete globalThis.window
  }
})

test('returning to an earlier page restores its original size after a later page shrinks', async () => {
  const history = Array.from({ length: 60 }, (_, index) => job(`history-${index}`, 'SUCCESS'))
  globalThis.window = {
    setTimeout: () => 0,
    __DSH_TEST_BRIDGE__: ({ method, params }) => {
      if (method !== 'getJobs') return { ok: false, code: 'E_UNKNOWN_METHOD', error: method }
      if (params.offset >= 50 && params.limit > 3)
        return { ok: false, code: 'E_RESPONSE_TOO_LARGE', error: '应答超过大小上限' }
      const jobs = history.slice(params.offset, params.offset + params.limit)
      const end = params.offset + jobs.length
      return { ok: true, data: {
        jobs, total: history.length, nextOffset: end < history.length ? end : null,
        activeTotal: 0, historyTotal: history.length,
      } }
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
    await until(() => w.state.jobsStatus === 'ready')
    const first = w.historyJobs().map(item => item.id)
    assert.equal(first.length, 50)
    w.nextJobsPage()
    await until(() => w.state.jobsOffset === 50 && !w.state.jobsLoading)
    assert.equal(w.historyJobs().length, 3)
    w.previousJobsPage()
    await until(() => w.state.jobsOffset === 0 && !w.state.jobsLoading)
    assert.deepEqual(w.historyJobs().map(item => item.id), first)
    assert.equal(w.state.jobsNextOffset, 50)
  } finally {
    await server.close()
    delete globalThis.window
  }
})

test('an oversized single task reports an error without retrying indefinitely', async () => {
  const limits = []
  globalThis.window = {
    setTimeout: () => 0,
    __DSH_TEST_BRIDGE__: ({ method, params }) => {
      if (method !== 'getJobs') return { ok: false, code: 'E_UNKNOWN_METHOD', error: method }
      limits.push(params.limit)
      return { ok: false, code: 'E_RESPONSE_TOO_LARGE', error: '单个任务过大' }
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
    await until(() => w.state.jobsStatus === 'error')
    assert.match(w.state.jobsError, /E_RESPONSE_TOO_LARGE/)
    assert.deepEqual(limits, [50, 25, 12, 6, 3, 1])
  } finally {
    await server.close()
    delete globalThis.window
  }
})

test('one oversized task is reconstructed from bounded item pages', async () => {
  const entry = job('oversized', 'INTERRUPTED')
  const items = Array.from({ length: 800 }, (_, index) => ({
    ...entry.items[0], componentId: `component-${index}`, message: '故'.repeat(500),
  }))
  const calls = []
  globalThis.window = {
    setTimeout: () => 0,
    __DSH_TEST_BRIDGE__: ({ method, params }) => {
      calls.push({ method, params })
      if (method === 'getJobs')
        return { ok: false, code: 'E_RESPONSE_TOO_LARGE', error: '应答超过大小上限' }
      if (method === 'getJobsItemPage') {
        const slice = items.slice(params.itemOffset, params.itemOffset + 100)
        const next = params.itemOffset + slice.length
        return { ok: true, data: {
          snapshotId: 'snapshot-1',
          total: 1,
          nextOffset: null,
          activeTotal: 0,
          historyTotal: 1,
          job: { ...entry, total: items.length, items: slice },
          itemOffset: params.itemOffset,
          nextItemOffset: next < items.length ? next : null,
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
    await until(() => w.state.jobsStatus === 'ready' || w.state.jobsStatus === 'error')
    assert.equal(w.state.jobsStatus, 'ready', w.state.jobsError)
    assert.deepEqual(w.historyJobs()[0].items.map(item => item.componentId),
      items.map(item => item.componentId))
    assert.equal(w.state.jobsHistoryTotal, 1)
    assert.equal(calls.filter(call => call.method === 'getJobsItemPage').length, 8)
  } finally {
    await server.close()
    delete globalThis.window
  }
})

test('oversized task item pages reject a changed snapshot', async () => {
  const entry = job('changing', 'RUNNING')
  globalThis.window = {
    setTimeout: () => 0,
    __DSH_TEST_BRIDGE__: ({ method, params }) => method === 'getJobsItemPage'
      ? { ok: true, data: {
          snapshotId: params.itemOffset === 0 ? 'first' : 'different',
          total: 1, nextOffset: null, activeTotal: 1, historyTotal: 0,
          job: { ...entry, total: 2, items: entry.items },
          itemOffset: params.itemOffset,
          nextItemOffset: params.itemOffset === 0 ? 1 : null,
        } }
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
    const { api } = await server.ssrLoadModule('/src/api.ts')
    await assert.rejects(() => api.getJobsWithItemPages(0, 'active'),
      error => error.code === 'E_INVALID_RESPONSE')
  } finally {
    await server.close()
    delete globalThis.window
  }
})

test('a job event during a page request is not overwritten by an older response', async () => {
  let handler
  let releasePage
  let delayPage = false
  let current = job('active-1', 'RUNNING')
  let calls = 0
  globalThis.window = {
    setTimeout: () => 0,
    setInterval: () => 0,
    chrome: { webview: {
      postMessage() {},
      addEventListener: (_, listener) => { handler = listener },
      removeEventListener() {},
    } },
    __DSH_TEST_BRIDGE__: ({ method }) => {
      if (method === 'getJobs') {
        calls += 1
        const reply = { ok: true, data: {
          jobs: [current], total: 1, nextOffset: null, activeTotal: 1, historyTotal: 0,
        } }
        if (delayPage) {
          delayPage = false
          return new Promise(resolve => { releasePage = () => resolve(reply) })
        }
        return reply
      }
      if (method === 'getSnapshotPage') return { ok: true, data: {
        snapshotId: 'snapshot', total: 0, offset: 0, nextOffset: null,
        snapshot: { source: 'local', generatedAt: 'test', components: [] },
      } }
      if (method === 'completeSnapshotPages') return { ok: true, data: { completed: true } }
      if (method === 'getNotifications') return { ok: true, data: { items: [], total: 0, unread: 0 } }
      if (method === 'getConfig') return { ok: true, data: { workspaceRoot: 'C:\\fixture' } }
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
    await w.init()
    assert.equal(w.activeJobs()[0].ok, 0)
    delayPage = true
    const oldPage = w.loadJobsPage(0)
    await until(() => typeof releasePage === 'function')
    current = { ...current, ok: 1 }
    handler({ data: { event: 'JOB_UPDATED', current } })
    assert.equal(w.activeJobs()[0].ok, 1)
    releasePage()
    await oldPage
    await until(() => calls >= 3 && !w.state.jobsLoading)
    assert.equal(w.activeJobs()[0].ok, 1)
  } finally {
    await server.close()
    delete globalThis.window
  }
})

test('active job progress does not restart an in-flight history page', async () => {
  let handler
  let releaseHistory
  let historyCalls = 0
  const active = job('active-1', 'RUNNING')
  const history = job('history-1', 'SUCCESS')
  globalThis.window = {
    setTimeout: () => 0,
    setInterval: () => 0,
    chrome: { webview: {
      postMessage() {},
      addEventListener: (_, listener) => { handler = listener },
      removeEventListener() {},
    } },
    __DSH_TEST_BRIDGE__: ({ method, params }) => {
      if (method === 'getJobs') {
        const reply = { ok: true, data: {
          jobs: params.segment === 'history' ? [history] : [active],
          total: 1, nextOffset: null, activeTotal: 1, historyTotal: 1,
        } }
        if (params.segment === 'history' && ++historyCalls === 1)
          return new Promise(resolve => { releaseHistory = () => resolve(reply) })
        return reply
      }
      if (method === 'getSnapshotPage') return { ok: true, data: {
        snapshotId: 'snapshot', total: 0, offset: 0, nextOffset: null,
        snapshot: { source: 'local', generatedAt: 'test', components: [] },
      } }
      if (method === 'completeSnapshotPages') return { ok: true, data: { completed: true } }
      if (method === 'getNotifications') return { ok: true, data: { items: [], total: 0, unread: 0 } }
      if (method === 'getConfig') return { ok: true, data: { workspaceRoot: 'C:\\fixture' } }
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
    await w.init()
    w.setTasksSegment('history')
    await until(() => typeof releaseHistory === 'function')
    handler({ data: { event: 'JOB_UPDATED', current: { ...active, ok: 1 } } })
    releaseHistory()
    await until(() => !w.state.jobsLoading && w.historyJobs().length === 1)
    assert.equal(historyCalls, 1)
    assert.equal(w.historyJobs()[0].id, history.id)
  } finally {
    await server.close()
    delete globalThis.window
  }
})

test('a job finishing during a history request reloads the history page', async () => {
  let handler
  let releaseHistory
  let historyCalls = 0
  const active = job('active-1', 'RUNNING')
  let history = [job('history-1', 'SUCCESS')]
  globalThis.window = {
    setTimeout: () => 0,
    setInterval: () => 0,
    chrome: { webview: {
      postMessage() {},
      addEventListener: (_, listener) => { handler = listener },
      removeEventListener() {},
    } },
    __DSH_TEST_BRIDGE__: ({ method, params }) => {
      if (method === 'getJobs') {
        const reply = { ok: true, data: {
          jobs: params.segment === 'history' ? history : [active],
          total: params.segment === 'history' ? history.length : 1,
          nextOffset: null, activeTotal: 1, historyTotal: history.length,
        } }
        if (params.segment === 'history' && ++historyCalls === 1)
          return new Promise(resolve => { releaseHistory = () => resolve(reply) })
        return reply
      }
      if (method === 'getSnapshotPage') return { ok: true, data: {
        snapshotId: 'snapshot', total: 0, offset: 0, nextOffset: null,
        snapshot: { source: 'local', generatedAt: 'test', components: [] },
      } }
      if (method === 'completeSnapshotPages') return { ok: true, data: { completed: true } }
      if (method === 'getNotifications') return { ok: true, data: { items: [], total: 0, unread: 0 } }
      if (method === 'getConfig') return { ok: true, data: { workspaceRoot: 'C:\\fixture' } }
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
    await w.init()
    w.setTasksSegment('history')
    await until(() => typeof releaseHistory === 'function')
    const finished = job('active-1', 'SUCCESS')
    history = [finished, ...history]
    handler({ data: { event: 'JOB_UPDATED', current: finished } })
    releaseHistory()
    await until(() => !w.state.jobsLoading && w.historyJobs().length === 2)
    assert.equal(historyCalls, 2)
    assert.ok(w.historyJobs().some(item => item.id === finished.id))
  } finally {
    await server.close()
    delete globalThis.window
  }
})

function job(id, state) {
  return {
    id, kind: 'FETCH', state, total: 1, ok: 0, failed: 0, skipped: 0,
    createdAt: '2026-01-01T00:00:00Z', startedAt: '2026-01-01T00:00:00Z',
    finishedAt: state === 'RUNNING' ? null : '2026-01-01T00:00:01Z',
    cancellable: state === 'RUNNING', dryRun: false, cancelRequested: false,
    message: null,
    items: [{
      componentId: id, repoType: 'IMPL', repoName: `${id}_Impl`, state,
      startedAt: '2026-01-01T00:00:00Z', finishedAt: null, errorCode: null,
      message: state === 'INTERRUPTED' ? '结果未知，请先人工核对' : null,
      preHead: null, postHead: null, backupRef: null, preview: false,
    }],
  }
}

async function until(condition) {
  const deadline = Date.now() + 2000
  while (!condition() && Date.now() < deadline) await new Promise(resolve => setTimeout(resolve, 10))
  assert.ok(condition(), 'task center did not finish loading')
}
