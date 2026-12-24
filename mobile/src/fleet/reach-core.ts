// Whether the phone can reach a machine, as its connection says. A send that waits on the network shouldn't sit there
// after the connection has gone: it's called off, and goes again when the machine is back. No React Native in here.

/**
 * A signal for one send to a machine, aborted as soon as the machine isn't connected (at once if it isn't now). Call
 * `done` when the send is over, to stop listening. `subscribe` hears every change of the app's state.
 */
export function whileConnected(connected: () => boolean, subscribe: (listener: () => void) => () => void): { signal: AbortSignal; done: () => void } {
  const controller = new AbortController();
  if (!connected()) {
    controller.abort();
    return { signal: controller.signal, done: () => {} };
  }
  const unsubscribe = subscribe(() => {
    if (connected() || controller.signal.aborted) return;
    controller.abort();
    unsubscribe();
  });
  return { signal: controller.signal, done: unsubscribe };
}
