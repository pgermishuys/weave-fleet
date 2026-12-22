// The app's one outbox (outbox-core.ts): sends through each machine's api, keeps the queue in the phone's copy, and
// tries again whenever a machine's connection comes back. It doesn't try a machine whose connection is down, and a send
// on its way when the connection goes is called off (it waits, and goes again under the same id).
import { offline } from "./offline";
import { deliveryFor, Outbox, outcomeOf, type QueuedMessage } from "./outbox-core";
import type { FleetManager } from "./manager";

const newId = () => `phone-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 10)}`;

export function makeOutbox(manager: FleetManager): Outbox {
  const outbox = new Outbox({
    newId,
    load: () => offline.readOutbox<QueuedMessage>(),
    save: (messages) => void offline.saveOutbox(messages),
    reachable: (machineId) => manager.isConnected(machineId),
    send: async (message) => {
      const api = manager.apiFor(message.machineId);
      if (!api) return { kind: "unreachable" };
      const reach = manager.whileConnected(message.machineId);
      try {
        const delivery = await deliveryOf(manager, message.machineId, message.sessionId);
        const receipt = await api.prompt(message.sessionId, message.text, message.id, undefined, delivery, reach.signal);
        return { kind: "sent", messageId: receipt?.messageId ?? null };
      } catch (error) {
        return outcomeOf(error);
      } finally {
        reach.done();
      }
    },
  });
  manager.onMachineLive((machineId) => outbox.nudge(machineId));
  return outbox;
}

/**
 * Steered where the session's harness steers by default, as the desktop sends it: otherwise a message sent during a
 * turn holds its send open until the turn ends, and reads as unsent. The harnesses are read once if no screen has yet.
 */
export async function deliveryOf(manager: FleetManager, machineId: string, sessionId: string): Promise<"steer" | undefined> {
  const harnessType = manager.itemsOf(machineId).find((item) => item.session.id === sessionId)?.harnessType;
  const harnesses = manager.dataOf(machineId)?.harnesses;
  if (!harnessType || !harnesses) return undefined;
  if (harnesses.state.value === undefined) await harnesses.load();
  return deliveryFor(harnessType, harnesses.state.value);
}
