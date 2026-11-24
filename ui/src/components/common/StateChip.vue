<script setup lang="ts">
import { computed } from 'vue'
import { stateLabel, stateMeta } from '../../viewmodel'

const props = withDefaults(defineProps<{ state: string; compact?: boolean; showIcon?: boolean }>(), {
  compact: false,
  showIcon: true,
})

const meta = computed(() => stateMeta(props.state))
const tone = computed(() => meta.value.tone)
</script>

<template>
  <span
    class="state-chip"
    :class="[`tone-${tone} chip-tone-${tone}`, { compact }]"
    :title="stateLabel(state)"
    :aria-label="stateLabel(state)"
    role="img"
  >
    <span v-if="showIcon" class="ico" aria-hidden="true">{{ meta.icon }}</span>
    <span v-if="!compact" class="txt">{{ meta.label }}</span>
  </span>
</template>

<style scoped>
.state-chip {
  display: inline-flex;
  align-items: center;
  gap: 3px;
  height: var(--chip-h);
  max-width: 100%;
  padding: 0 6px;
  border: 1px solid transparent;
  border-radius: var(--r-chip);
  font-size: 11px;
  font-weight: 600;
  line-height: 1;
  white-space: nowrap;
  overflow: hidden;
  /* 复用全局 chip-tone-* 色系 */
}
.state-chip.compact {
  width: var(--chip-h);
  padding: 0;
  justify-content: center;
}
.ico { font-size: 10px; line-height: 1; }
.txt { overflow: hidden; text-overflow: ellipsis; }
/* neutral / hatched 的 border-style 覆盖 */
.state-chip.tone-neutral { border-style: dashed; }
</style>
