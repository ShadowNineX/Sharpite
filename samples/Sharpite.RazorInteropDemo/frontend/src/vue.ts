import { createApp, h, ref, withDirectives } from 'vue';
import { razorDirective, vueComponent } from '@sharpite/razor-interop/vue';
import type { CounterProps, RazorProps } from './types';

export const Vue = vueComponent<CounterProps, number>(({ value }, emit) =>
  h('button', { class: 'step', onClick: () => emit(value + 1) }, [
    h('span', value), h('b', '+1')
  ])
);

const counter = razorDirective<RazorProps>('counter');

export function startVue(target: HTMLElement) {
  const value = ref(0);
  const events = ref(0);
  const mounted = ref(true);
  const selected = (next: number) => {
    value.value = next;
    events.value++;
  };
  createApp({
    render: () => [
      h('h3', 'Vue'),
      h('div', { class: 'surface', 'data-events': events.value }, mounted.value
        ? [withDirectives(h('div'), [[counter, { value: value.value, selected } satisfies RazorProps]])]
        : []),
      h('button', { class: 'toggle', onClick: () => { mounted.value = !mounted.value; } },
        mounted.value ? 'Unmount' : 'Mount')
    ]
  }).mount(target);
}
