import { greet } from '@sharpite/bindings';

const name = document.querySelector<HTMLInputElement>('#name')!;
const result = document.querySelector<HTMLParagraphElement>('#result')!;
document.querySelector<HTMLButtonElement>('#greet')!.addEventListener('click', async () => {
  result.textContent = await greet(name.value);
});
