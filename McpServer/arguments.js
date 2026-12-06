// Shared by the stdio bridge and schema smoke tests.
function validateValue(schema, value, path, applyDefaults, errors) {
  const types = Array.isArray(schema.type) ? schema.type : [schema.type];
  const matches = type => {
    switch (type) {
      case "object": return value !== null && typeof value === "object" && !Array.isArray(value);
      case "array": return Array.isArray(value);
      case "integer": return Number.isInteger(value);
      case "number": return typeof value === "number" && Number.isFinite(value);
      case "null": return value === null;
      case undefined: return true;
      default: return typeof value === type;
    }
  };
  if (!types.some(matches) || (schema.enum && !schema.enum.includes(value))) {
    errors.push("'" + path + "' must be " + (schema.enum ? schema.enum.join("|") : types.join("|")));
    return value;
  }
  if (Array.isArray(value)) {
    if (schema.minItems && value.length < schema.minItems)
      errors.push("'" + path + "' must contain at least " + schema.minItems + " items");
    return schema.items ? value.map((item, index) => validateValue(schema.items, item, path + "[" + index + "]", false, errors)) : value;
  }
  if (value !== null && typeof value === "object" && (schema.properties || schema.additionalProperties !== undefined)) {
    const properties = schema.properties || {};
    const entries = [];
    for (const [key, item] of Object.entries(value)) {
      if (Object.prototype.hasOwnProperty.call(properties, key)) {
        // null означает «не задан», как раньше; осмысленный null только там, где схема его допускает (например, zkps)
        const propertyType = properties[key].type;
        if (item === null && !(Array.isArray(propertyType) && propertyType.includes("null"))) continue;
        const childPath = path ? path + "." + key : key;
        entries.push([key, validateValue(properties[key], item, childPath, false, errors)]);
      } else if (schema.additionalProperties === true || typeof schema.additionalProperties === "object") {
        const childPath = path ? path + "." + key : key;
        entries.push([key, schema.additionalProperties === true ? item : validateValue(schema.additionalProperties, item, childPath, false, errors)]);
      } else {
        const childPath = path ? path + "." + key : key;
        errors.push("unknown '" + childPath + "' (allowed: " + Object.keys(properties).join(", ") + ")");
      }
    }
    const result = Object.fromEntries(entries);
    if (applyDefaults) {
      for (const [key, definition] of Object.entries(properties))
        if (!Object.prototype.hasOwnProperty.call(result, key) && Object.prototype.hasOwnProperty.call(definition, "default"))
          result[key] = definition.default;
    }
    for (const key of schema.required || [])
      if (!Object.prototype.hasOwnProperty.call(result, key))
        errors.push("'" + (path ? path + "." + key : key) + "' is required");
    return result;
  }
  return value;
}

export function prepareArguments(tool, args) {
  const schema = tool.inputSchema || {};
  const rootSchema = { type: "object", ...schema, properties: schema.properties || {} };
  const errors = [];
  const result = validateValue(rootSchema, args === undefined || args === null ? {} : args, "", true, errors);
  if (errors.length) throw new Error("Invalid arguments for " + tool.name + ": " + errors.join("; "));
  return result;
}
