import { greeter } from '/sharpite/bindings.js';

const form = document.querySelector('form');
const name = document.querySelector('#name');
const result = document.querySelector('output');

async function greet() {
  try { result.textContent = await greeter.greet(name.value); }
  catch { result.textContent = 'Could not reach the greeting service.'; }
}

form.addEventListener('submit', event => {
  event.preventDefault();
  void greet();
});
void greet();
