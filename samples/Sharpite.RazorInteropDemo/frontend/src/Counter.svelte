<script lang="ts">
  import type { IslandProps } from '@sharpite/razor-interop/svelte';
  import type { CounterProps } from './types';

  let { state: counter, emit }: IslandProps<CounterProps, number> = $props();
</script>

<button class="step" onclick={() => emit($counter.value + 1)}>
  <span>{$counter.value}</span> <b>+1</b>
</button>
