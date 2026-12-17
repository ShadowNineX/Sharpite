<script lang="ts">
  import { greet } from '@sharpite/bindings';

  let name = $state('Tails');
  let result = $state('');

  async function submit(event: SubmitEvent) {
    event.preventDefault();
    try {
      result = await greet(name);
    } catch (error) {
      result = String(error);
    }
  }
</script>

<form onsubmit={submit}>
  <label for="name">Your name</label>
  <div class="row">
    <input id="name" bind:value={name} />
    <button type="submit">Say hello</button>
  </div>
  <p role="status">{result}</p>
</form>
