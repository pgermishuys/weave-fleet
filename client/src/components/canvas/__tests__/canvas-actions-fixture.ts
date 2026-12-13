/** What `GET /api/canvas-actions` answers for the Browser kind (BrowserCanvasKind.Actions), for tests that mount the app strip. */
export const BROWSER_ACTIONS = [
  {
    kind: "browser",
    actions: [
      { name: "start", title: "Start", description: "Starts the app again; it isn't running.", icon: "play", when: "notLive", toggle: false, asks: false },
      { name: "restart", title: "Restart", description: "Restarts the app Fleet runs for this canvas.", icon: "rotate-ccw", when: "live", toggle: false, asks: false },
      { name: "stop", title: "Stop", description: "Stops the app and its whole process tree.", icon: "square", when: "live", toggle: false, asks: false },
      { name: "output", title: "Output", description: "Reads the app's recent output. In the app strip it shows or hides the output panel.", icon: "scroll-text", when: "always", toggle: true, asks: false },
    ],
  },
];
