import { ref } from 'vue';
import { greet } from '@sharpite/bindings';

export function useGreeting() {
  const name = ref('Tails');
  const result = ref('');

  async function submit() {
    try {
      result.value = await greet(name.value);
    } catch (error) {
      result.value = String(error);
    }
  }

  return { name, result, submit };
}
