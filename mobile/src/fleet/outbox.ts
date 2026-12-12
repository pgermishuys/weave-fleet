// The app's one outbox (outbox-core.ts): sends through each machine's api, keeps the queue in the phone's copy, and
// tries again whenever a machine's connection comes back.
import { offline } from "./offline";
import { Outbox, outcomeOf, type QueuedMessage } from "./outbox-core";
import type { FleetManager } from "./manager";

const newId = () => `phone-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 10)}`;

export function makeOutbox(manager: FleetManager): Outbox {
  const outbox = new Outbox({
    newId,
    load: () => offline.readOutbox<QueuedMessage>(),
    save: (messages) => void offline.saveOutbox(messages),
    send: async (message) => {
      const api = manager.apiFor(message.machineId);
      if (!api) return { kind: "unreachable" };
      try {
        const receipt = await api.prompt(message.sessionId, message.text, message.id);
        return { kind: "sent", messageId: receipt?.messageId ?? null };
      } catch (error) {
        return outcomeOf(error);
      }
    },
  });
  manager.onMachineLive((machineId) => outbox.nudge(machineId));
  return outbox;
}
