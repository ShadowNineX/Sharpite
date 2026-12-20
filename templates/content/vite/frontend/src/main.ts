import { greet } from '@sharpite/bindings';
import './styles/app.css';

const form = document.querySelector<HTMLFormElement>('#greeting');
const name = document.querySelector<HTMLInputElement>('#name');
const submit = document.querySelector<HTMLButtonElement>('#greet');
const result = document.querySelector<HTMLParagraphElement>('#result');

if (!form || !name || !submit || !result) {
  throw new Error('The greeting form is incomplete.');
}

form.addEventListener('submit', async event => {
  event.preventDefault();
  if (submit.disabled) return;

  submit.disabled = true;
  try {
    result.textContent = await greet(name.value);
  } catch (error) {
    result.textContent = error instanceof Error ? error.message : String(error);
  } finally {
    submit.disabled = false;
  }
});
