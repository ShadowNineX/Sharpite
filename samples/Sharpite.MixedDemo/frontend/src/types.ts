export interface CounterProps { value: number }
export interface RazorProps extends CounterProps { selected: (value: number) => void }
