import { useState } from 'react';
import { createRoot } from 'react-dom/client';
import { razorComponent, reactComponent } from '@sharpite/razor-interop/react';
import type { CounterProps, RazorProps } from './types';

export const React = reactComponent<CounterProps, number>(({ value }, emit) =>
  <button className="step" onClick={() => emit(value + 1)}>
    <span>{value}</span> <b>+1</b>
  </button>
);

const Counter = razorComponent<RazorProps>('counter');

function Owner() {
  const [value, setValue] = useState(0);
  const [events, setEvents] = useState(0);
  const selected = (next: number) => {
    setValue(next);
    setEvents(count => count + 1);
  };
  const [mounted, setMounted] = useState(true);
  return <>
    <h3>React</h3>
    <div className="surface" data-events={events}>{mounted && <Counter value={value} selected={selected} />}</div>
    <button className="toggle" onClick={() => setMounted(!mounted)}>{mounted ? 'Unmount' : 'Mount'}</button>
  </>;
}

export function startReact(target: HTMLElement) {
  createRoot(target).render(<Owner />);
}
