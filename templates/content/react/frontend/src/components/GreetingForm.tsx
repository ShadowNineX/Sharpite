import { useState, type FormEvent } from 'react';
import { greet } from '@sharpite/bindings';

export default function GreetingForm() {
  const [name, setName] = useState('Tails');
  const [result, setResult] = useState('');

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    try {
      setResult(await greet(name));
    } catch (error) {
      setResult(String(error));
    }
  }

  return (
    <form onSubmit={submit}>
      <label htmlFor="name">Your name</label>
      <div className="row">
        <input id="name" value={name} onChange={event => setName(event.target.value)} />
        <button type="submit">Say hello</button>
      </div>
      <p role="status">{result}</p>
    </form>
  );
}
