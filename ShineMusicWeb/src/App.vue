<script setup lang="ts">
import { watch } from 'vue'
import { clearPlayer } from '@/services/player'
import { isAuthenticated, sessionGeneration } from '@/services/session'

watch([sessionGeneration, isAuthenticated], clearPlayer, { flush: 'sync' })
</script>

<template>
  <router-view v-slot="{ Component, route }">
    <component :is="Component" v-if="route.meta.public === true || isAuthenticated" :key="sessionGeneration" />
  </router-view>
</template>
