import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import { prepareArguments } from "../../McpServer/arguments.js";

const root = process.argv[2];
const tools = JSON.parse(fs.readFileSync(path.join(root, "McpServer", "tools.json"), "utf8")).tools;
const code = fs.readFileSync(path.join(root, "Mcp", "McpCommandExecutor.cs"), "utf8");
const deferredFileWrites = new Set(["export_marking_account", "export_schedule", "export_elements_data"]);
const temporaryViewOperations = new Set(["show_elements", "clash_detection"]);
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
const profile = get("set_clash_profile");
assert.equal(prepareArguments(profile, {}).dryRun, true);
assert.throws(() => prepareArguments(profile, {patch:{keywords:{"ОВ":"required"}}}), /keywords/);
for (const name of ["connect_pipes", "connect_sprinklers"]) {
  const tool = get(name);
  assert.equal(prepareArguments(tool, {}).avoidClashes, true);
  assert.deepEqual(prepareArguments(tool, {allowWallCrossing:["123",456]}).allowWallCrossing, ["123",456]);
  assert.throws(() => prepareArguments(tool, {allowWallCrossing:"123"}), /allowWallCrossing/);
}
const clashDetection = get("clash_detection");
assert.equal(prepareArguments(clashDetection, {}).highlight, false);
assert.equal(prepareArguments(clashDetection, {}).clear, false);
for (const name of ["connect_pipes", "connect_sprinklers", "clash_detection", "diagnose_pipe_connections", "analyze_sprinkler_patterns", "analyze_connection_obstacles"]) {
  const tool = get(name);
  assert.equal(prepareArguments(tool, {}).maxElements, 500, name);
  assert(tool.timeoutSeconds > 30 && tool.description.includes("needsSelection"), name);
  if (name === "analyze_connection_obstacles") {
    const legacy = prepareArguments(tool, {maxSeconds: 12});
    assert.equal(legacy.maxSeconds, 12);
    assert.equal(legacy.timeLimitSec, undefined);
  } else assert.equal(prepareArguments(tool, {}).timeLimitSec, 30, name);
  assert.throws(() => prepareArguments(tool, {timeLimitSec: "30"}), /timeLimitSec/);
}
assert.equal(prepareArguments(get("clash_detection"), {}).maxElements, 500);
assert.equal(prepareArguments(get("connect_pipes"), {}).verbose, false);
assert.equal(prepareArguments(get("connect_sprinklers"), {verbose: true}).verbose, true);
const pipeDimensions = get("dimension_pipes");
assert.equal(prepareArguments(pipeDimensions, {}).offsetPaperMm, 4);
assert.equal(prepareArguments(pipeDimensions, {}).anchor, "structure");
assert.equal(prepareArguments(pipeDimensions, {}).dryRun, true);
const sprinklerConnections = get("connect_sprinklers");
const sprinklerPreview = prepareArguments(sprinklerConnections, {});
assert.equal(sprinklerPreview.dryRun, true);
assert.equal(sprinklerPreview.confirmBranches, false);
assert.equal(sprinklerPreview.tapMode, "perpendicular");
assert.equal(sprinklerPreview.uprightDropMm, 150);
assert.equal(sprinklerPreview.branchRiseMinMm, 60);
assert.equal(sprinklerPreview.branchLegMinMm, 200);
assert.equal(sprinklerPreview.offsetMaxMm, 600);
const sprinklerOverrides = prepareArguments(sprinklerConnections, { tapMode: "along_row", tapType: "12345" });
assert.equal(sprinklerOverrides.tapMode, "along_row");
assert.equal(sprinklerOverrides.tapType, "12345");
assert.throws(() => prepareArguments(sprinklerConnections, { tapMode: "diagonal" }), /tapMode/);
assert.equal(sprinklerConnections.inputSchema.properties.offsetMaxMm.minimum, 0);
const arrange = get("arrange_annotations");
const arrangePreview = prepareArguments(arrange, {});
assert.equal(arrangePreview.dryRun, true);
assert.equal(arrangePreview.onlyPlaced, false);
assert.equal(arrangePreview.maxShiftMm, 3000);
assert.equal(arrangePreview.noLeaderShiftMm, 300);
assert.equal(arrangePreview.batchSize, 200);
assert.throws(() => prepareArguments(arrange, { categories: ["equipment"] }), /categories/);
const inspect = get("inspect_annotations");
assert.equal(inspect.annotations.readOnlyHint, true);
assert.deepEqual(prepareArguments(inspect, {}), {});
assert.deepEqual(prepareArguments(inspect, { ids: ["10080208"] }), { ids: ["10080208"] });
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
