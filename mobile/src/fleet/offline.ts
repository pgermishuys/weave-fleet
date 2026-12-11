// The phone's copy of what it has shown (offline-core.ts), kept in a folder of the app's own documents: the system
// doesn't clear it to make room, as it may a cache, and it goes when the app is uninstalled.
import { Directory, File, Paths } from "expo-file-system";
import { OfflineStore, type Disk } from "./offline-core";

let folder: Directory | null = null;
function dir(): Directory {
  if (!folder) {
    folder = new Directory(Paths.document, "offline");
    folder.create({ idempotent: true, intermediates: true });
  }
  return folder;
}

const disk: Disk = {
  async read(name) {
    const file = new File(dir(), name);
    return file.exists ? file.text() : null;
  },
  async write(name, text) {
    const file = new File(dir(), name);
    // Written beside it first, then moved over it: a write cut off halfway leaves the old copy, not half a file.
    const next = new File(dir(), `${name}.next`);
    if (next.exists) next.delete();
    next.create();
    await next.write(text);
    await next.move(file, { overwrite: true });
  },
  async remove(name) {
    const file = new File(dir(), name);
    if (file.exists) file.delete();
  },
};

export const offline = new OfflineStore(disk);
