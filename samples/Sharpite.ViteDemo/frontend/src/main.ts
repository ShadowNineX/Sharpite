import { greet, confirm, isSmokeTest } from '@sharpite/bindings';

const name = document.querySelector<HTMLInputElement>('#name')!;
const result = document.querySelector<HTMLParagraphElement>('#result')!;
const button = document.querySelector<HTMLButtonElement>('#greet')!;
button.addEventListener('click', async () => {
  result.textContent = await greet(name.value);
});

if (await isSmokeTest()) {
  const updated = new MutationObserver(() => {
    updated.disconnect();
    void confirm(result.textContent);
  });
  updated.observe(result, { childList: true });
  name.value = 'Vite';
  button.click();
}
