<script lang="ts">
  import { razorAction } from '@sharpite/razor-interop/svelte';
  import { fromAction } from 'svelte/attachments';
  import type { RazorProps } from './types';

  let value = $state(0);
  let events = $state(0);
  let mounted = $state(true);
  const selected = (next: number) => {
    value = next;
    events++;
  };
  const counter = fromAction(razorAction<RazorProps>('counter'), () => ({ value, selected }));
</script>

<h3>Svelte</h3>
<div class="surface" data-events={events}>
  {#if mounted}
    <div {@attach counter}></div>
  {/if}
</div>
<button class="toggle" onclick={() => mounted = !mounted}>{mounted ? 'Unmount' : 'Mount'}</button>
