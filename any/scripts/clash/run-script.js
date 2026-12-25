// Run the production Script.js against a subscription config, unmodified.
// Argv: <script.js> <input.json> <output.json> <profileName>
const [scriptPath, inPath, outPath, profileName] = process.argv.slice(2);
const code = await Bun.file(scriptPath).text();
const main = new Function(code + "\n;return main;")();
const config = await Bun.file(inPath).json();
const result = main(config, profileName);
await Bun.write(outPath, JSON.stringify(result));
const groups = (result["proxy-groups"] || []).filter((g) => /^exit-/.test(g.name));
const listeners = result["listeners"] || [];
console.log(JSON.stringify({
  totalGroups: (result["proxy-groups"] || []).length,
  exitGroups: groups.length,
  listeners: listeners.length,
  depths: groups.map((g) => (g.proxies || []).length),
  members: Object.fromEntries(groups.map((g) => [g.name, g.proxies])),
}));
