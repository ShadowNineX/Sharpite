import { ref } from 'vue';
import { greet } from '@sharpite/bindings';

export function useGreeting() {
  const name = ref('Tails');
  const result = ref('');
  const submitting = ref(false);

  async function submit() {
    if (submitting.value) return;

    submitting.value = true;
    try {
      result.value = await greet(name.value);
    } catch (error) {
      result.value = error instanceof Error ? error.message : String(error);
    } finally {
      submitting.value = false;
    }
  }

  return { name, result, submitting, submit };
}
