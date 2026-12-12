// A long press on a session row: the sheet, and what its actions do. A screen calls `open` from the row's long
// press and draws `sheet` once.
import { useState, type ReactNode } from "react";
import { Alert, Platform } from "react-native";
import type { SessionListItem } from "~/fleet/api";
import { manager } from "~/fleet/hooks";
import { SessionActionsSheet } from "~/kit";

/** Archiving can't be undone from the phone (it has no Archived list), so it asks first. */
function confirmArchive(title: string): Promise<boolean> {
  const message = "It leaves the lists here and on your machine. You can restore it from Archived in Fleet on your machine.";
  if (Platform.OS === "web") return Promise.resolve(!!globalThis.confirm?.(message));
  return new Promise((resolve) => Alert.alert(`Archive "${title}"?`, message, [
    { text: "Cancel", style: "cancel", onPress: () => resolve(false) },
    { text: "Archive", style: "destructive", onPress: () => resolve(true) },
  ], { cancelable: true, onDismiss: () => resolve(false) }));
}

export function useSessionActions(): { open: (machineId: string, item: SessionListItem) => void; sheet: ReactNode } {
  const [target, setTarget] = useState<{ machineId: string; item: SessionListItem } | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const close = () => { if (!busy) setTarget(null); };

  async function run(action: (api: NonNullable<ReturnType<typeof manager.apiFor>>, sessionId: string) => Promise<unknown>) {
    if (!target) return;
    const api = manager.apiFor(target.machineId);
    if (!api) { setError("The machine can't be reached."); return; }
    setBusy(true);
    setError(null);
    try {
      await action(api, target.item.session.id);
      setTarget(null);
      // The lists show it before the machine's event lands.
      void manager.refresh();
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setBusy(false);
    }
  }

  const pinned = target?.item.pinOrder !== null && target?.item.pinOrder !== undefined;
  const title = target?.item.session.title ?? "";
  const sheet = (
    <SessionActionsSheet
      testID="session-actions" open={!!target} onClose={close} title={title} pinned={pinned} busy={busy} error={error}
      onPin={() => void run((api, id) => (pinned ? api.unpin(id) : api.pin(id)))}
      onRename={(name) => void run((api, id) => api.rename(id, name))}
      onArchive={() => void confirmArchive(title).then((yes) => (yes ? run((api, id) => api.archive(id)) : undefined))}
    />
  );
  return {
    open: (machineId, item) => { setError(null); setTarget({ machineId, item }); },
    sheet,
  };
}
