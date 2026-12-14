<script setup lang="ts">
defineProps<{ title: string; description: string }>()
</script>

<template>
  <view class="empty-music">
    <view class="record-sleeve" aria-hidden="true"><view class="record"><view class="record-label"><view /></view></view><view class="sleeve-line" /></view>
    <text class="empty-title">{{ title }}</text>
    <text class="empty-description">{{ description }}</text>
    <view class="empty-actions"><slot /></view>
  </view>
</template>

<style scoped lang="scss">
.empty-music { display:flex; flex-direction:column; align-items:flex-start; box-sizing:border-box; padding:32px 24px; margin:12px 0 24px; border-radius:20px; background:var(--sm-surface); color:var(--sm-text); overflow:hidden; }
.record-sleeve { position:relative; width:132px; height:112px; margin:0 0 30px 8px; }
.record { position:absolute; left:18px; width:112px; height:112px; display:flex; align-items:center; justify-content:center; box-sizing:border-box; border:1px solid var(--sm-text-3); border-radius:50%; background:var(--sm-surface-2); }
.record::before,.record::after { content:''; position:absolute; inset:10px; border:1px solid var(--sm-divider); border-radius:50%; }
.record::after { inset:20px; }
.record-label { display:flex; align-items:center; justify-content:center; width:38px; height:38px; border-radius:50%; background:var(--sm-accent); }
.record-label view { width:6px; height:6px; border-radius:50%; background:var(--sm-page-bg); }
.sleeve-line { position:absolute; left:0; bottom:0; width:42px; height:84px; border-left:2px solid var(--sm-accent); border-bottom:2px solid var(--sm-accent); }
.empty-title { display:block; max-width:22ch; font-size:24px; line-height:1.4; font-weight:600; }
.empty-description { display:block; max-width:36ch; margin-top:12px; font-size:13px; line-height:1.8; color:var(--sm-text-2); }
.empty-actions { display:flex; flex-wrap:wrap; align-items:center; gap:12px; margin-top:24px; }
@media(min-width:800px) { .empty-music { padding:40px; } }
</style>
