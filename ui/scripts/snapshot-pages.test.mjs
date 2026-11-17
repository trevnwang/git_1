import assert from 'node:assert/strict'
import test from 'node:test'
import { api } from '../src/api.ts'

function bridgeFor(count, corrupt = false) {
  const items = Array.from({ length: count }, (_, i) => ({
    componentId: `component-${i}`,
    aggregateState: 'SYNCED',
    severityRank: 1,
    branch: 'x'.repeat(2100),
    repos: [{ repoType: 'IMPL', state: 'SYNCED', headSha: `sha-${i}`, isLocal: true }],
    flags: [],
  }))
  const calls = []
  globalThis.window = {
    __DSH_TEST_BRIDGE__: ({ method, params }) => {
      calls.push({ method, params })
      if (method === 'completeSnapshotPages') return { ok: true, data: { completed: true } }
      if (method !== 'getSnapshotPage') return { ok: false, code: 'E_UNKNOWN_METHOD', error: method }
      const offset = params.offset ?? 0
      const components = items.slice(offset, offset + 100)
      const next = offset + components.length
      return {
        ok: true,
        data: {
          snapshotId: corrupt && offset > 0 ? 'wrong' : 'stable',
          total: count,
          offset,
          nextOffset: next < count ? next : null,
          snapshot: { source: 'local', generatedAt: 'test', components, counts: { components: count, repos: 0, missingRepos: 0 } },
        },
      }
    },
  }
  return { calls, items }
}

test('reads all pages in order and acknowledges only complete snapshots', async () => {
  const { calls, items } = bridgeFor(1100)
  assert.ok(JSON.stringify(items).length > 2 * 1024 * 1024)
  const result = await api.getSnapshot()
  assert.deepEqual(result.components.map(c => c.componentId), items.map(c => c.componentId))
  assert.equal(result.components[1099].repos[0].headSha, 'sha-1099')
  assert.equal(result.counts.components, 1100)
  assert.equal(calls.filter(c => c.method === 'getSnapshotPage').length, 11)
  assert.equal(calls.at(-1).method, 'completeSnapshotPages')
})

test('rejects mixed snapshot pages without acknowledging', async () => {
  const { calls } = bridgeFor(101, true)
  await assert.rejects(api.getSnapshot(), /快照/)
  assert.equal(calls.some(c => c.method === 'completeSnapshotPages'), false)
})

test('refresh uses paged refresh and handles an empty snapshot', async () => {
  const { calls } = bridgeFor(0)
  const result = await api.refresh()
  assert.equal(result.components.length, 0)
  assert.equal(calls[0].method, 'getSnapshotPage')
  assert.equal(calls[0].params.refresh, true)
})

test('rejects incomplete or non-progressing pages', async () => {
  const { calls } = bridgeFor(101)
  const original = window.__DSH_TEST_BRIDGE__
  window.__DSH_TEST_BRIDGE__ = req => {
    const reply = original(req)
    if (req.method === 'getSnapshotPage') reply.data.nextOffset = 0
    return reply
  }
  await assert.rejects(api.getSnapshot(), /快照/)
  assert.equal(calls.some(c => c.method === 'completeSnapshotPages'), false)
})

test('uses legacy snapshot only when the page method is unavailable', async () => {
  globalThis.window = {
    __DSH_TEST_BRIDGE__: ({ method }) => method === 'getSnapshotPage'
      ? { ok: false, code: 'E_UNKNOWN_METHOD', error: 'unknown' }
      : { ok: true, data: { source: 'local', generatedAt: 'test', components: [] } },
  }
  assert.equal((await api.getSnapshot()).source, 'local')
})
