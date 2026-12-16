import { greet } from '/sharpite/bindings.js';

const name = /** @type {HTMLInputElement} */ (document.querySelector('#name'));
const result = /** @type {HTMLParagraphElement} */ (document.querySelector('#result'));
document.querySelector('#greet')?.addEventListener('click', async () => {
  result.textContent = await greet(name.value);
});
