/**
 * Declared canvas kinds (Plan): canvases a package describes with a manifest, which the agent opens by kind and both it and
 * the user change with a JSON Patch. They sit behind Settings → Labs → Canvas kinds, off by default.
 */

/** The user preference behind the switch in Settings → Labs. Fleet reads it too: it decides the agent's three tools. */
export const CANVAS_KINDS_PREFERENCE_KEY = "CanvasKinds";
