import assert from 'node:assert/strict'
import test from 'node:test'
import { fileURLToPath } from 'node:url'
import { createServer } from 'vite'
import { createRenderer, ssrContextKey } from 'vue'

test('Ctrl/Cmd+F and Ctrl/Cmd+K focus and select the global search', async () => {
  let keydown
  let focused = 0
  let selected = 0
  globalThis.window = {
    setInterval: () => 1,
    clearInterval: () => {},
    addEventListener: (type, listener) => { if (type === 'keydown') keydown = listener },
    removeEventListener: () => {},
  }
  globalThis.document = {
    querySelector: (selector) => {
      assert.equal(selector, '[data-testid="title-search"]')
      return { focus: () => { focused++ }, select: () => { selected++ } }
    },
  }
  const server = await createServer({
    root: fileURLToPath(new URL('..', import.meta.url)),
    server: { middlewareMode: true },
    appType: 'custom',
    logLevel: 'silent',
  })

  try {
    const { useWorkbench } = await server.ssrLoadModule('/src/stores/workbench.ts')
    const w = useWorkbench()
    w.init = async () => {}
    w.loadHostInfo = async () => {}
    w.tickNow = () => {}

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
    try {
      assert.equal(typeof keydown, 'function')
      for (const [key, modifier, target] of [
        ['f', 'ctrlKey', 'BODY'],
        ['F', 'metaKey', 'INPUT'],
        ['k', 'ctrlKey', 'BODY'],
        ['k', 'metaKey', 'TEXTAREA'],
      ]) {
        let prevented = false
        const event = {
          key, ctrlKey: false, metaKey: false, target: { tagName: target },
          preventDefault: () => { prevented = true },
        }
        event[modifier] = true
        const before = focused
        keydown(event)
        assert.equal(prevented, true, `${modifier}+${key}`)
        assert.equal(focused, before + 1, `${modifier}+${key}`)
        assert.equal(selected, focused, `${modifier}+${key}`)
      }

      let prevented = false
      keydown({ key: 'f', ctrlKey: false, metaKey: false, target: { tagName: 'BODY' },
        preventDefault: () => { prevented = true } })
      assert.equal(prevented, false)
      assert.equal(focused, 4)
    } finally {
      app.unmount()
    }
  } finally {
    await server.close()
    delete globalThis.window
    delete globalThis.document
  }
})
