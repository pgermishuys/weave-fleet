<script setup lang="ts">
import { RouterProvider } from "@tanstack/vue-router";
import { ConfirmHost } from "@/components/ui/confirm";
import { useSessionUnreadStore } from "@/stores/session-unread";
import { useUnsavedFilesGuard } from "@/composables/use-unsaved-files-guard";
import { usePluginPreferenceSync } from "@/plugins/use-plugin-switch";
import { router } from "./router";

useSessionUnreadStore();
useUnsavedFilesGuard();
usePluginPreferenceSync();
</script>

<template>
  <RouterProvider :router="router" />
  <ConfirmHost />
</template>
