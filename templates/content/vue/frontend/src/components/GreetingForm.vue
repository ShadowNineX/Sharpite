<script setup lang="ts">
import { useGreeting } from '../composables/useGreeting';

const { name, result, submitting, submit } = useGreeting();
</script>

<template>
  <form @submit.prevent="submit">
    <label for="name">Your name</label>
    <div class="row">
      <input id="name" name="name" v-model="name" />
      <button type="submit" :disabled="submitting">Say hello</button>
    </div>
    <p role="status">{{ result }}</p>
  </form>
</template>
