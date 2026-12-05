import assert from 'node:assert/strict'
import test from 'node:test'
import { fileURLToPath } from 'node:url'
import vue from '@vitejs/plugin-vue'
import { createSSRApp } from 'vue'
import { renderToString } from 'vue/server-renderer'
import { createServer } from 'vite'

test('settings accurately describe encrypted credential storage', async () => {
  globalThis.window = { setTimeout: () => 0 }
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
    const { default: ModalHost } = await server.ssrLoadModule('/src/components/overlays/ModalHost.vue')
    useWorkbench().state.overlays.modal = 'settings'
    const html = await renderToString(createSSRApp(ModalHost))
    assert.match(html, /DPAPI.*config\.json.*明文.*配置文件.*日志/)
    assert.doesNotMatch(html, /token\.bin|不写入 config\.json/)
  } finally {
    await server.close()
    delete globalThis.window
  }
})

test('configuration changes warn before saving and restart only after a successful save', async (t) => {
  globalThis.window = { setTimeout: () => 0 }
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
    const current = {
      status: 'ready',
      workspaceRoot: 'C:\\workspace-old',
      giteaBaseUrl: 'https://example.invalid',
      giteaOrg: 'old-org',
      allowInsecureHttp: false,
      hasToken: false,
      configPath: 'config.json',
      loadError: '',
    }
    const changed = { workspaceRoot: 'C:\\workspace-new', giteaBaseUrl: current.giteaBaseUrl, giteaOrg: current.giteaOrg }
    const unchanged = { workspaceRoot: current.workspaceRoot, giteaBaseUrl: current.giteaBaseUrl, giteaOrg: current.giteaOrg }

    function setup(replies) {
      const calls = []
      w.closeConfirm()
      w.state.hostConfig = { ...current }
      globalThis.window.__DSH_TEST_BRIDGE__ = ({ method }) => {
        calls.push(method)
        if (method === 'getConfig') return { ok: true, data: current }
        return replies[method] ?? { ok: false, code: 'E_TEST', error: 'unexpected request' }
      }
      return calls
    }

    function confirmRestart() {
      const dialog = w.state.overlays.confirm
      assert.ok(dialog, 'changing connection settings should warn before saving')
      assert.match(dialog.body + ' ' + (dialog.detail ?? ''), /中断/)
      assert.match(dialog.body + ' ' + (dialog.detail ?? ''), /不.*自动/)
      dialog.onConfirm()
    }

    await t.test('changed settings are saved and restarted by one host request', async () => {
      const calls = setup({
        saveConfig: { ok: true, data: { saved: true, restartRequired: true, restarting: true, configPath: 'config.json' } },
        restartApp: { ok: true, data: { restarting: true } },
      })
      const saving = w.saveHostConfig(changed)
      confirmRestart()
      const result = await saving
      assert.equal(result.ok, true)
      assert.deepEqual(calls, ['saveConfig'])
      assert.match(result.message, /重启/)
    })

    await t.test('canceling the warning does not save or restart', async () => {
      const calls = setup({})
      const saving = w.saveHostConfig(changed)
      const dialog = w.state.overlays.confirm
      assert.ok(dialog)
      w.closeConfirm()
      dialog.onCancel?.()
      const result = await saving
      assert.equal(result.ok, false)
      assert.deepEqual(calls, [])
    })

    await t.test('unchanged settings do not restart', async () => {
      const calls = setup({
        saveConfig: { ok: true, data: { saved: true, restartRequired: false, configPath: 'config.json' } },
      })
      const result = await w.saveHostConfig(unchanged)
      assert.equal(result.ok, true)
      assert.equal(w.state.overlays.confirm, null)
      assert.ok(calls.includes('saveConfig'))
      assert.ok(!calls.includes('restartApp'))
      assert.doesNotMatch(result.message, /请重启|正在重启/)
    })

    await t.test('save failure is reported and never starts a replacement', async () => {
      const calls = setup({
        saveConfig: { ok: false, code: 'E_INTERNAL', error: '配置保存失败' },
      })
      const saving = w.saveHostConfig(changed)
      confirmRestart()
      const result = await saving
      assert.equal(result.ok, false)
      assert.match(result.message, /保存失败/)
      assert.deepEqual(calls, ['saveConfig'])
    })

    await t.test('a timed-out reply warns that the host may still save and restart', async () => {
      const { TIMEOUTS } = await server.ssrLoadModule('/src/api.ts')
      const originalTimeout = TIMEOUTS.saveConfig
      TIMEOUTS.saveConfig = 20
      let finish
      const calls = setup({
        saveConfig: new Promise((resolve) => { finish = resolve }),
      })
      try {
        const saving = w.saveHostConfig(changed)
        confirmRestart()
        const result = await saving
        assert.equal(result.ok, false)
        assert.match(result.message, /可能.*保存/)
        assert.match(result.message, /自动重启/)
        assert.deepEqual(calls, ['saveConfig'])
      } finally {
        TIMEOUTS.saveConfig = originalTimeout
        finish({ ok: true, data: { saved: true, restartRequired: true, restarting: true, configPath: 'config.json' } })
      }
    })

    await t.test('restart failure reports saved settings and the still-active old configuration', async () => {
      const calls = setup({
        saveConfig: { ok: false, code: 'E_INTERNAL', error: '配置已保存，但重启失败；当前进程仍使用旧配置。' },
      })
      const saving = w.saveHostConfig(changed)
      confirmRestart()
      const result = await saving
      assert.equal(result.ok, false)
      assert.match(result.message, /已保存/)
      assert.match(result.message, /重启失败/)
      assert.match(result.message, /旧配置/)
      assert.equal(w.state.hostConfig.workspaceRoot, current.workspaceRoot)
      assert.deepEqual(calls, ['saveConfig'])
    })
  } finally {
    await server.close()
    delete globalThis.window
  }
})
