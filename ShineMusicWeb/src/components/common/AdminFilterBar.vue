<script setup lang="ts">
defineSlots<{ default(): unknown; actions(): unknown }>()
</script>

<template>
  <div class="admin-filter-bar">
    <!-- Keep both slots as direct flex children so existing control widths and order are preserved. -->
    <slot />
    <slot name="actions" />
  </div>
</template>

<style scoped>
.admin-filter-bar {
  display: flex;
  flex-wrap: wrap;
  align-items: var(--filter-bar-align, center);
  justify-content: var(--filter-bar-justify, normal);
  gap: var(--filter-bar-gap, 10px);
  margin: var(--filter-bar-margin, 0);
}
</style>
