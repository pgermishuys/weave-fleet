import { useEffect, useState } from "react";
import { View } from "react-native";
import { Button } from "./controls";
import { OptionRow, TextField } from "./new-session";
import { Sheet } from "./sheet";
import { Text } from "./text";

/**
 * What a long press on a session offers: pin or unpin it, rename it, archive it. Rename swaps the list for a name
 * box. `busy` holds the sheet while an action runs; `error` says why the last one failed.
 */
export function SessionActionsSheet({ open, onClose, title, pinned, busy, error, onPin, onRename, onArchive, testID }: {
  open: boolean; onClose: () => void; title: string; pinned: boolean; busy?: boolean; error?: string | null;
  onPin: () => void; onRename: (title: string) => void; onArchive: () => void; testID?: string;
}) {
  const [renaming, setRenaming] = useState(false);
  const [name, setName] = useState(title);
  useEffect(() => {
    if (open) { setRenaming(false); setName(title); }
  }, [open, title]);
  const trimmed = name.trim();
  const save = () => { if (trimmed && trimmed !== title) onRename(trimmed); };
  return (
    <Sheet open={open} onClose={onClose} title={renaming ? "Rename session" : title} testID={testID}>
      {renaming ? (
        <View style={{ gap: 14 }}>
          <TextField testID="session-name" label="Name" value={name} onChangeText={setName} autoFocus onSubmitEditing={save} />
          {error ? <Text tone="error" size={13}>{error}</Text> : null}
          <View style={{ flexDirection: "row", gap: 8, justifyContent: "flex-end" }}>
            <Button testID="rename-cancel" label="Cancel" variant="ghost" onPress={() => setRenaming(false)} disabled={busy} />
            <Button testID="rename-save" label="Rename" variant="primary" onPress={save} loading={busy} disabled={!trimmed || trimmed === title} />
          </View>
        </View>
      ) : (
        <View style={{ gap: 2, opacity: busy ? 0.5 : 1 }} pointerEvents={busy ? "none" : "auto"}>
          <OptionRow testID="session-pin" icon="pin" title={pinned ? "Unpin" : "Pin"} detail={pinned ? "Back to its project" : "Keep it at the top of Projects"} onPress={onPin} />
          <OptionRow testID="session-rename" icon="edit" title="Rename" onPress={() => setRenaming(true)} />
          <OptionRow testID="session-archive" icon="archive" title="Archive" detail="Out of the lists; restore it in Fleet on your machine" onPress={onArchive} />
          {error ? <Text tone="error" size={13} style={{ paddingHorizontal: 10, paddingTop: 8 }}>{error}</Text> : null}
        </View>
      )}
    </Sheet>
  );
}
