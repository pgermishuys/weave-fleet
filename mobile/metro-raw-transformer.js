// The terminal runs xterm.js inside a WebView, so the app carries xterm's scripts as text rather than as modules: an
// import of a file in RAW becomes `module.exports = "<its source>"` (src/fleet/xterm-source.ts). Everything else goes
// to Expo's own transformer.
const path = require("path");
const upstream = require("@expo/metro-config/build/babel-transformer");

const RAW = [path.join("@xterm", "xterm", "lib", "xterm.js"), path.join("@xterm", "addon-fit", "lib", "addon-fit.js")];

module.exports.transform = function transform(props) {
  const file = path.normalize(props.filename);
  if (RAW.some((raw) => file.endsWith(raw))) {
    return upstream.transform({ ...props, src: `module.exports = ${JSON.stringify(props.src)};` });
  }
  return upstream.transform(props);
};
