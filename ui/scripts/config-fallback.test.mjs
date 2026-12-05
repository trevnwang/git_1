import assert from 'node:assert/strict'
import test from 'node:test'
import { readFile } from 'node:fs/promises'
import { fileURLToPath } from 'node:url'
import { compile } from '@vue/compiler-dom'
import { compileScript, parse } from '@vue/compiler-sfc'
import vue from '@vitejs/plugin-vue'
import * as Vue from 'vue'
import { createRenderer, nextTick, ssrContextKey } from 'vue'
import { createServer } from 'vite'

const config = {
  workspaceRoot: null,
  giteaBaseUrl: 'https://example.invalid',
  giteaOrg: 'retained-team',
  allowInsecureHttp: true,
  hasToken: true,
  configPath: 'fixture-config.json',
  loadError: null,
}

test('a live Host mock snapshot still loads and preserves configuration in onboarding', async () => {
  await withWorkbench({ config }, async ({ w, root, calls }) => {
    await w.init()
    await until(() => w.state.hostConfig.status === 'ready')
    assert.equal(w.state.overlays.modal, 'onboarding')
    assert.equal(w.state.hostConfig.giteaBaseUrl, config.giteaBaseUrl)
    assert.equal(w.state.hostConfig.giteaOrg, config.giteaOrg)
    await nextTick()

    input(root, 'onboarding-workspace', 'C:\\new-workspace')
    await click(root, 'onboarding-next')
    assert.equal(find(root, 'onboarding-gitea-url').value, config.giteaBaseUrl)
    assert.equal(find(root, 'onboarding-gitea-org').value, config.giteaOrg)
    await click(root, 'onboarding-next')
    await click(root, 'onboarding-next')
    const saving = find(root, 'onboarding-finish').props.onClick()
    await until(() => w.state.overlays.confirm !== null)
    w.state.overlays.confirm.onConfirm()
    await saving
    const saved = calls.find(call => call.method === 'saveConfig')
    assert.equal(saved.params.giteaBaseUrl, config.giteaBaseUrl)
    assert.equal(saved.params.giteaOrg, config.giteaOrg)
    assert.equal(saved.params.allowInsecureHttp, true)
  })
})

test('a failed configuration read is visible and cannot submit blank settings', async () => {
  await withWorkbench({ configError: '配置读取失败' }, async ({ w, root, calls }) => {
    await w.init()
    assert.equal(w.state.hostConfig.status, 'error')
    assert.equal(w.state.overlays.modal, null)
    w.openModal('settings')
    await until(() => w.state.hostConfig.status === 'error')
    await nextTick()
    assert.match(find(root, 'config-load-error').text, /配置读取失败/)
    assert.equal(find(root, 'settings-save-config').props.disabled, true)
    const result = await w.saveHostConfig({ workspaceRoot: 'C:\\new-workspace', giteaBaseUrl: '', giteaOrg: '' })
    assert.equal(result.ok, false)
    assert.match(result.message, /配置.*读取/)
    assert.equal(calls.some(call => call.method === 'saveConfig'), false)
  })
})

test('a Host-reported configuration file read failure cannot submit fallback values', async () => {
  const failed = {
    ...config, workspaceRoot: null, giteaBaseUrl: null, giteaOrg: null,
    hasToken: false, loadError: '配置文件读取失败（JsonException）：fixture-config.json',
  }
  await withWorkbench({ config: failed }, async ({ w, root, calls }) => {
    await w.init()
    assert.equal(w.state.hostConfig.status, 'error')
    assert.equal(w.state.overlays.modal, null)
    w.openModal('settings')
    await until(() => w.state.hostConfig.status === 'error')
    await nextTick()
    assert.match(find(root, 'config-load-error').text, /配置文件读取失败/)
    assert.equal(find(root, 'settings-save-config').props.disabled, true)
    const result = await w.saveHostConfig({ workspaceRoot: 'C:\\new-workspace', giteaBaseUrl: '', giteaOrg: '' })
    assert.equal(result.ok, false)
    assert.equal(calls.some(call => call.method === 'saveConfig'), false)
  })
})

test('a missing configuration file still allows first-time setup', async () => {
  const firstRun = {
    ...config, workspaceRoot: null, giteaBaseUrl: null, giteaOrg: null,
    hasToken: false, loadError: '未找到配置文件：fixture-config.json',
  }
  await withWorkbench({ config: firstRun }, async ({ w, root }) => {
    await w.init()
    await nextTick()
    assert.equal(w.state.hostConfig.status, 'ready')
    assert.equal(w.state.overlays.modal, 'onboarding')
    assert.equal(find(root, 'onboarding-next').props.disabled, false)
  })
})

test('an incomplete Host configuration cannot be treated as blank connection settings', async () => {
  const { giteaBaseUrl: _omitted, ...incomplete } = config
  await withWorkbench({ config: incomplete }, async ({ w, calls }) => {
    await w.init()
    assert.equal(w.state.hostConfig.status, 'error')
    const result = await w.saveHostConfig({ workspaceRoot: 'C:\\new-workspace', giteaBaseUrl: '', giteaOrg: '' })
    assert.equal(result.ok, false)
    assert.match(result.message, /配置.*读取/)
    assert.equal(calls.some(call => call.method === 'saveConfig'), false)
  })
})

test('a configuration read failure during confirmation blocks the stale save', async () => {
  await withWorkbench({ config }, async ({ w, calls, host }) => {
    await w.init()
    const saving = w.saveHostConfig({
      workspaceRoot: 'C:\\new-workspace',
      giteaBaseUrl: config.giteaBaseUrl,
      giteaOrg: config.giteaOrg,
      allowInsecureHttp: config.allowInsecureHttp,
    })
    await until(() => w.state.overlays.confirm !== null)
    const dialog = w.state.overlays.confirm
    host.configError = '配置读取失败'
    await w.loadHostConfig()
    dialog.onConfirm()
    const result = await saving
    assert.equal(result.ok, false)
    assert.match(result.message, /配置.*读取/)
    assert.equal(calls.some(call => call.method === 'saveConfig'), false)
  })
})

test('a late configuration response cannot overwrite a newer successful read', async () => {
  await withWorkbench({ config }, async ({ w, host }) => {
    await w.init()
    host.delayNextConfig = true
    const olderRead = w.loadHostConfig()
    await until(() => typeof host.releaseConfig === 'function')
    host.config = { ...config, giteaOrg: 'newer-team' }
    await w.loadHostConfig()
    assert.equal(w.state.hostConfig.giteaOrg, 'newer-team')
    host.releaseConfig()
    await olderRead
    assert.equal(w.state.hostConfig.giteaOrg, 'newer-team')
    assert.equal(w.state.hostConfig.status, 'ready')
  })
})

test('published Host recovery resumes snapshot polling and real job updates', async () => {
  await withWorkbench({ config: { ...config, workspaceRoot: 'C:\\unavailable-workspace' } },
    async ({ w, calls, host, emit }) => {
      await w.init()
      assert.equal(w.state.source, 'mock')
      host.source = 'local'
      host.generatedAt = 'host-recovered'
      w.tickNow()
      await until(() => w.state.source === 'local' && w.state.jobsSource === 'host' && !w.state.jobsLoading)
      assert.equal(w.state.mockFallback, false)
      assert.ok(calls.some(call => call.method === 'getSnapshotPage' && call.params.limit === 1))
      assert.ok(calls.some(call => call.method === 'getJobs'))

      const active = {
        id: 'real-job', kind: 'FETCH', state: 'RUNNING', total: 1, ok: 0, failed: 0, skipped: 0,
        createdAt: '2026-01-01T00:00:00Z', startedAt: '2026-01-01T00:00:00Z',
        finishedAt: null, cancellable: true, items: [],
      }
      host.jobs = [active]
      emit({ event: 'JOB_UPDATED', current: active })
      await until(() => w.activeJobs().some(job => job.id === 'real-job'))
    })
})

test('manual refresh retries the live Host rather than regenerating a mock snapshot', async () => {
  await withWorkbench({ config: { ...config, workspaceRoot: 'C:\\unavailable-workspace' } },
    async ({ w, calls, host }) => {
      await w.init()
      host.recoverOnRefresh = true
      await w.refresh()
      assert.ok(calls.some(call => call.method === 'getSnapshotPage' && call.params.refresh === true))
      assert.equal(w.state.source, 'local')
      assert.equal(w.state.mockFallback, false)
    })
})

test('snapshot read failures keep bounded retries and polling can recover afterwards', async () => {
  await withWorkbench({ config, snapshotFailures: 3 }, async ({ w, calls, host, scheduled }) => {
    await w.init()
    assert.equal(w.state.hostFailed, true)
    const first = scheduled.filter(timer => !timer.canceled).at(-1)
    assert.equal(first.ms, 5_000)
    first.callback()
    await until(() => calls.filter(call => call.method === 'getSnapshotPage').length === 2 && !w.state.booting)
    const second = scheduled.filter(timer => !timer.canceled).at(-1)
    assert.equal(second.ms, 15_000)
    second.callback()
    await until(() => calls.filter(call => call.method === 'getSnapshotPage').length === 3 && !w.state.booting)
    assert.equal(scheduled.filter(timer => !timer.canceled).length, 0)

    host.source = 'local'
    host.generatedAt = 'host-recovered-after-failures'
    w.tickNow()
    await until(() => w.state.source === 'local')
    assert.equal(w.state.hostFailed, false)
  })
})

async function withWorkbench(options, run) {
  let handler
  const calls = []
  const scheduled = []
  const realSetTimeout = globalThis.setTimeout
  const realClearTimeout = globalThis.clearTimeout
  if (options.snapshotFailures) {
    globalThis.setTimeout = (callback, ms, ...args) => {
      if (ms !== 5_000 && ms !== 15_000) return realSetTimeout(callback, ms, ...args)
      const timer = { ms, canceled: false, unref() { return this }, ref() { return this } }
      timer.callback = () => { if (!timer.canceled) { timer.canceled = true; callback(...args) } }
      scheduled.push(timer)
      return timer
    }
    globalThis.clearTimeout = timer => {
      if (scheduled.includes(timer)) timer.canceled = true
      else realClearTimeout(timer)
    }
  }
  const host = {
    source: 'mock', generatedAt: 'host-mock', jobs: [], recoverOnRefresh: false,
    snapshotFailures: options.snapshotFailures ?? 0, configError: options.configError,
    config: options.config, delayNextConfig: false, releaseConfig: undefined,
  }
  globalThis.document = { activeElement: null }
  globalThis.window = {
    setTimeout: (callback, ms) => {
      if (ms === 600) queueMicrotask(callback)
      return 0
    },
    setInterval: () => 1,
    clearInterval: () => {},
    chrome: { webview: {
      postMessage() {},
      addEventListener: (_, listener) => { handler = listener },
      removeEventListener: () => {},
    } },
    __DSH_TEST_BRIDGE__: ({ method, params }) => {
      calls.push({ method, params })
      if (method === 'getSnapshotPage') {
        if (host.snapshotFailures > 0) {
          host.snapshotFailures--
          return { ok: false, code: 'E_IO_ERROR', error: '快照暂不可用' }
        }
        if (params.refresh && host.recoverOnRefresh) {
          host.source = 'local'
          host.generatedAt = 'host-refreshed'
        }
        return { ok: true, data: {
          snapshotId: 'snapshot', total: 0, offset: 0, nextOffset: null,
          snapshot: {
            source: host.source,
            workspaceRoot: host.source === 'mock' ? null : 'C:\\recovered-workspace',
            error: host.source === 'mock' ? '工作区不可用' : null,
            generatedAt: host.generatedAt,
            components: [],
          },
        } }
      }
      if (method === 'completeSnapshotPages') return { ok: true, data: { completed: true } }
      if (method === 'getConfig') {
        const reply = host.configError
          ? { ok: false, code: 'E_IO_ERROR', error: host.configError }
          : { ok: true, data: host.config }
        if (host.delayNextConfig) {
          host.delayNextConfig = false
          return new Promise(resolve => { host.releaseConfig = () => resolve(reply) })
        }
        return reply
      }
      if (method === 'getJobs') return { ok: true, data: {
        jobs: host.jobs, total: host.jobs.length, nextOffset: null,
        activeTotal: host.jobs.length, historyTotal: 0,
      } }
      if (method === 'getNotifications') return { ok: true, data: { items: [], total: 0, unread: 0 } }
      if (method === 'saveConfig') return { ok: true, data: {
        saved: true, restartRequired: true, restarting: true, configPath: config.configPath,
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
  let app
  try {
    const { useWorkbench } = await server.ssrLoadModule('/src/stores/workbench.ts')
    const ModalHost = (await server.ssrLoadModule('/src/components/overlays/ModalHost.vue')).default
    const source = await readFile(new URL('../src/components/overlays/ModalHost.vue', import.meta.url), 'utf8')
    const { descriptor } = parse(source)
    const bindings = compileScript(descriptor, { id: 'config-fallback-test' }).bindings
    const { code } = compile(descriptor.template.content, { mode: 'function', prefixIdentifiers: true, bindingMetadata: bindings })
    ModalHost.render = new Function('Vue', code)(Vue)
    const root = element('root')
    app = renderer().createApp(ModalHost)
    app.provide(ssrContextKey, {})
    app.mount(root)
    await run({ w: useWorkbench(), root, calls, host, scheduled, emit: data => handler({ data }) })
  } finally {
    app?.unmount()
    await server.close()
    globalThis.setTimeout = realSetTimeout
    globalThis.clearTimeout = realClearTimeout
    delete globalThis.window
    delete globalThis.document
  }
}

function element(type, text = '') {
  const node = {
    type, text, tagName: type.toUpperCase(), props: {}, children: [], parent: null, value: '', listeners: {},
    addEventListener(name, callback) { (this.listeners[name] ??= []).push(callback) },
    removeEventListener() {},
    querySelector() { return null },
    querySelectorAll() { return [] },
    hasAttribute(name) { return name in this.props },
    setAttribute(name, value) { this.props[name] = value },
    removeAttribute(name) { delete this.props[name] },
  }
  return node
}

function renderer() {
  return createRenderer({
    createElement: type => element(type),
    createText: text => element('#text', text),
    createComment: text => element('#comment', text),
    setText(node, text) { node.text = text },
    setElementText(node, text) { node.text = text; node.children = [] },
    insert(node, parent, anchor) {
      if (node.parent) {
        const old = node.parent.children.indexOf(node)
        if (old >= 0) node.parent.children.splice(old, 1)
      }
      node.parent = parent
      const index = anchor ? parent.children.indexOf(anchor) : -1
      parent.children.splice(index < 0 ? parent.children.length : index, 0, node)
    },
    remove(node) {
      const index = node.parent?.children.indexOf(node) ?? -1
      if (index >= 0) node.parent.children.splice(index, 1)
      node.parent = null
    },
    parentNode: node => node.parent,
    nextSibling(node) {
      const siblings = node.parent?.children ?? []
      return siblings[siblings.indexOf(node) + 1] ?? null
    },
    patchProp(node, key, _previous, value) {
      node.props[key] = value
      if (key === 'value' || key === 'checked' || key === 'disabled') node[key] = value
    },
  })
}

function find(root, id) {
  if (root.props['data-testid'] === id) return root
  for (const child of root.children) {
    const match = find(child, id)
    if (match) return match
  }
  return null
}

function input(root, id, value) {
  const node = find(root, id)
  assert.ok(node, `missing ${id}`)
  node.value = value
  for (const callback of node.listeners.input ?? []) callback({ target: node })
}

async function click(root, id) {
  const node = find(root, id)
  assert.ok(node, `missing ${id}`)
  await node.props.onClick()
  await nextTick()
}

async function until(condition) {
  const deadline = Date.now() + 2000
  while (!condition() && Date.now() < deadline) await new Promise(resolve => setTimeout(resolve, 10))
  assert.ok(condition(), 'condition did not become true')
}
