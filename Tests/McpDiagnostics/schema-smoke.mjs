import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import { prepareArguments } from "../../McpServer/arguments.js";

const root = process.argv[2];
const tools = JSON.parse(fs.readFileSync(path.join(root, "McpServer", "tools.json"), "utf8")).tools;
const code = fs.readFileSync(path.join(root, "Mcp", "McpCommandExecutor.cs"), "utf8");
const deferredFileWrites = new Set(["export_marking_account", "export_schedule", "export_elements_data"]);
const temporaryViewOperations = new Set(["show_elements"]);
const names = new Set();
const sample = schema => {
  if ("default" in schema) return schema.default;
  if (schema.enum) return schema.enum[0];
  switch (schema.type) {
    case "object":
      return Object.fromEntries((schema.required || []).map(key => [key, sample(schema.properties[key])]));
    case "array":
      return Array.from({ length: schema.minItems || 0 }, () => sample(schema.items));
    case "boolean": return false;
    case "integer":
    case "number": return schema.minimum || 1;
    default: return "value";
  }
};

for (const tool of tools) {
  const name = tool.name;
  assert(!names.has(name), "Duplicate schema " + name);
  names.add(name);
  assert(code.includes('Register("' + name + '"'), "Missing handler " + name);
  assert(Number.isFinite(tool.timeoutSeconds) && tool.timeoutSeconds > 0, "Missing timeout " + name);
  const input = sample(tool.inputSchema);
  const output = prepareArguments(tool, input);
  const preview = tool.inputSchema.properties.dryRun;
  if (preview || (tool.annotations?.readOnlyHint !== true &&
      !deferredFileWrites.has(name) && !temporaryViewOperations.has(name))) {
    assert.equal(preview?.default, true, "Unsafe dryRun default " + name);
    assert.equal(output.dryRun, true, "Preview not applied " + name);
  }
  assert.throws(() => prepareArguments(tool, { ...input, unknownArgument: true }),
    /unknown 'unknownArgument'/, "Unexpected arguments accepted " + name);
}

const get = name => tools.find(tool => tool.name === name);
const settings = get("set_marking_settings");
const family = { name: "test", bco: "X" };
assert.deepEqual(prepareArguments(settings, { families: [family] }).families, [family]);
assert.deepEqual(prepareArguments(settings, { families: [{ ...family, zkps: null }] }).families,
  [{ ...family, zkps: null }]);
assert.throws(() => prepareArguments(settings, { families: [{ ...family, unknown: false }] }),
  /unknown 'families\[0\]\.unknown'/);
assert.throws(() => prepareArguments(settings, { families: [null] }), /must be object/);
assert.throws(() => prepareArguments(get("wipe_empty_tags"), { View: "План 1", dryRun: false }),
  /unknown 'View'/);
const dictionary = { ids: ["1"], values: { "Параметр": "значение" } };
assert.deepEqual(prepareArguments(get("set_parameter_values"), dictionary).values, dictionary.values);
const openSchema = { name: "open", inputSchema: { type: "object", properties: {}, additionalProperties: true } };
assert.deepEqual(prepareArguments(openSchema, { custom: true }), { custom: true });
console.log("PASS: " + names.size + " MCP schemas, handlers, timeouts, preview defaults, unknown arguments and nested patches");
