import { greet } from './sharpite/bindings.js';

const name = document.querySelector('#name');
const result = document.querySelector('#result');
document.querySelector('#greet').addEventListener('click', async () => {
  result.textContent = await greet(name.value);
});
