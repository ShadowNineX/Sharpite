<script setup lang="ts">
import { useGreeting } from './useGreeting';

const { name, result, submit } = useGreeting();
</script>

<template>
  <form @submit.prevent="submit">
    <label for="name">Your name</label>
    <div class="row">
      <input id="name" v-model="name" />
      <button type="submit">Say hello</button>
    </div>
    <p role="status">{{ result }}</p>
  </form>
</template>
