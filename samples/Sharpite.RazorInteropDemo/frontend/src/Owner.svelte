<script lang="ts">
  import { razorAction } from '@sharpite/razor-interop/svelte';
  import type { RazorProps } from './types';

  const counter = razorAction<RazorProps>('counter');
  let value = $state(0);
  let events = $state(0);
  let mounted = $state(true);
  const selected = (next: number) => {
    value = next;
    events++;
  };
</script>

<h3>Svelte</h3>
<div class="surface" data-events={events}>
  {#if mounted}
    <div use:counter={{ value, selected }}></div>
  {/if}
</div>
<button class="toggle" onclick={() => mounted = !mounted}>{mounted ? 'Unmount' : 'Mount'}</button>
