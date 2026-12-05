<script setup lang="ts">
import { computed, nextTick, ref, watch } from 'vue'
import type { PullStrategy } from '../../api'
import { useWorkbench } from '../../stores/workbench'

const w = useWorkbench()
const review = computed(() => w.state.pullReview)
const dialog = ref<HTMLElement | null>(null)
const page = ref(0)
const pageSize = 50
const pageCount = computed(() => Math.max(1, Math.ceil(review.value.items.length / pageSize)))
const visibleItems = computed(() => review.value.items.slice(page.value * pageSize, (page.value + 1) * pageSize))
const diverged = computed(() => review.value.items.filter((item) => item.state === 'DIVERGED'))
const selectedCount = computed(() => diverged.value.filter((item) =>
  review.value.choices[JSON.stringify([item.componentId, item.repoType])],
).length)
const canSubmit = computed(() => review.value.status === 'ready' && selectedCount.value === diverged.value.length)

let previousFocus: HTMLElement | null = null
watch(() => review.value.status, (status, previous) => {
  if (typeof document === 'undefined') return
  if (previous === 'idle' && status !== 'idle') {
    previousFocus = document.activeElement instanceof HTMLElement ? document.activeElement : null
    page.value = 0
    void nextTick(() => dialog.value?.querySelector<HTMLElement>('button')?.focus())
  } else if (status === 'idle' && previousFocus) {
    previousFocus.focus()
    previousFocus = null
  }
})

function choose(componentId: string, repoType: string, event: Event): void {
  const value = (event.target as HTMLSelectElement).value
  if (value === 'MERGE' || value === 'REBASE') w.choosePullStrategy(componentId, repoType, value as PullStrategy)
}

function onKeydown(event: KeyboardEvent): void {
  if (event.key === 'Escape') {
    event.preventDefault()
    event.stopPropagation()
    void w.cancelPullReview()
    return
  }
  if (event.key !== 'Tab') return
  const nodes = [...(dialog.value?.querySelectorAll<HTMLElement>('button, select') ?? [])]
    .filter((node) => !node.hasAttribute('disabled'))
  if (nodes.length === 0) return
  const first = nodes[0]
  const last = nodes[nodes.length - 1]
  if (event.shiftKey && document.activeElement === first) {
    event.preventDefault()
    last.focus()
  } else if (!event.shiftKey && document.activeElement === last) {
    event.preventDefault()
    first.focus()
  }
}
</script>

<template>
  <div v-if="review.status !== 'idle'" class="overlay">
    <section
      ref="dialog"
      class="pull-review"
      role="dialog"
      aria-modal="true"
      aria-label="PULL 预检与整合方式"
      data-testid="pull-review-dialog"
      @keydown="onKeydown"
    >
      <header>
        <h2>PULL 预检与整合方式</h2>
        <p>预检会更新远端跟踪引用；开始前不会修改本地分支或工作区。</p>
      </header>
      <p v-if="review.status === 'preparing'" class="status" role="status">
        正在预检 {{ review.completed }} / {{ review.targetTotal }} 仓…
      </p>
      <template v-if="review.status === 'ready' || review.status === 'submitting'">
        <div v-if="diverged.length" class="choices">
          <span>分叉仓 {{ diverged.length }} 个，已选择 {{ selectedCount }} 个</span>
          <button type="button" :disabled="review.status !== 'ready'" @click="w.applyPullStrategyToAll('MERGE')">全部 Merge</button>
          <button type="button" :disabled="review.status !== 'ready'" @click="w.applyPullStrategyToAll('REBASE')">全部 Rebase</button>
        </div>
        <p v-if="diverged.length" class="hint">Rebase 会改写本地提交历史；真正发生文件冲突时需人工处理。</p>
        <div class="rows">
          <div v-for="item in visibleItems" :key="JSON.stringify([item.componentId, item.repoType])" class="row">
            <div class="repo">
              <strong>{{ item.repoName || `${item.componentId} / ${item.repoType}` }}</strong>
              <span v-if="item.state === 'DIVERGED'" class="hint">
                {{ item.branch }} · 本地 {{ item.localHead?.slice(0, 8) }} · 远端 {{ item.remoteHead?.slice(0, 8) }}
              </span>
              <span v-else class="failure">{{ item.errorCode }} {{ item.message }}</span>
            </div>
            <label v-if="item.state === 'DIVERGED'">
              <span class="sr-only">{{ item.componentId }} {{ item.repoType }} 整合方式</span>
              <select
                :value="review.choices[JSON.stringify([item.componentId, item.repoType])] || ''"
                :disabled="review.status !== 'ready'"
                @change="choose(item.componentId, item.repoType, $event)"
              >
                <option value="" disabled>请选择</option>
                <option value="MERGE">Merge</option>
                <option value="REBASE">Rebase</option>
              </select>
            </label>
          </div>
        </div>
        <div v-if="pageCount > 1" class="pagination">
          <button type="button" :disabled="page === 0" @click="page--">上一页</button>
          <span>{{ page + 1 }} / {{ pageCount }}</span>
          <button type="button" :disabled="page + 1 >= pageCount" @click="page++">下一页</button>
        </div>
      </template>
      <p v-if="review.error" class="failure status" role="alert">{{ review.error }}</p>
      <footer>
        <button type="button" :disabled="review.status === 'submitting' || review.status === 'canceling'" @click="w.cancelPullReview()">
          {{ review.submissionUnknown ? '关闭并查看任务' : '停止 PULL' }}
        </button>
        <button v-if="review.status === 'ready' || review.status === 'submitting'" type="button" class="primary" :disabled="!canSubmit" @click="w.submitPullReview()">
          {{ review.status === 'submitting' ? '正在提交…' : '开始 PULL' }}
        </button>
      </footer>
    </section>
  </div>
</template>

<style scoped>
.overlay { position: fixed; inset: 0; z-index: calc(var(--z-modal) + 1); display: grid; place-items: center; padding: 16px; background: rgb(10 12 16 / 40%); }
.pull-review { width: min(760px, 96vw); max-height: 90vh; display: flex; flex-direction: column; background: var(--surface); border: 1px solid var(--border); border-radius: var(--r-panel); box-shadow: 0 20px 48px rgb(0 0 0 / 28%); }
header, footer, .choices, .pagination { display: flex; align-items: center; gap: 8px; padding: 10px 14px; }
header { display: block; }
h2 { margin: 0; font-size: 15px; }
header p, .hint { margin: 5px 14px; color: var(--text-2); font-size: 12px; }
header p { margin: 5px 0 0; }
.choices span { margin-right: auto; }
.choices, .pagination { font-size: 12px; }
.rows { overflow: auto; margin: 0 14px; border: 1px solid var(--border); border-radius: 4px; }
.row { display: flex; align-items: center; gap: 12px; padding: 8px; border-bottom: 1px solid var(--border); }
.row:last-child { border-bottom: 0; }
.repo { flex: 1; min-width: 0; display: flex; flex-direction: column; font-size: 12px; overflow-wrap: anywhere; }
.repo .hint { margin: 3px 0 0; }
.failure { color: var(--st-danger-fg); overflow-wrap: anywhere; }
.status { padding: 8px 14px; font-size: 12px; }
.pagination { justify-content: center; }
footer { justify-content: flex-end; border-top: 1px solid var(--border); }
button, select { min-height: 30px; padding: 0 10px; border: 1px solid var(--border); border-radius: var(--r-btn); background: var(--surface); color: var(--text); }
button:not(:disabled) { cursor: pointer; }
.primary { border-color: var(--st-info-bd); background: var(--st-info-bg); color: var(--st-info-fg); }
.sr-only { position: absolute; width: 1px; height: 1px; padding: 0; margin: -1px; overflow: hidden; clip: rect(0, 0, 0, 0); white-space: nowrap; border: 0; }
</style>
