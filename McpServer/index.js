#!/usr/bin/env node
// MCP server for the AerBIM Manager Revit add-in (PluginForRevit2022).
//
//   AI client (Claude Code / Claude Desktop) --stdio--> this server --WebSocket--> Revit add-in (localhost:8965)
//
// Tools are declared in tools.json; every call is forwarded to the add-in command of the same name
// (Mcp/McpCommandExecutor.cs). Adding a command = register it in C# + add an entry to tools.json.
//
// The message format follows REVIT_MCP_study (MIT, github.com/shuotao/REVIT_MCP_study):
//   request  {"CommandName", "Parameters", "RequestId"}
//   response {"Success", "Data", "Error", "RequestId"}
//
// stdout belongs to the MCP protocol: log only to stderr.

import { randomUUID } from "node:crypto";
import { createHash } from "node:crypto";
import { readFileSync, statSync, watch } from "node:fs";
import { join } from "node:path";
import WebSocket from "ws";
import { prepareArguments } from "./arguments.js";
import { Server } from "@modelcontextprotocol/sdk/server/index.js";
import { StdioServerTransport } from "@modelcontextprotocol/sdk/server/stdio.js";
import { CallToolRequestSchema, ListToolsRequestSchema } from "@modelcontextprotocol/sdk/types.js";

const DEFAULT_PORT = 8965;
const CONNECT_TIMEOUT_MS = 5000;
const COMMAND_TIMEOUT_MS = 120000;

function getPort() {
  const raw = process.env.AERBIM_MCP_PORT;
  const port = raw ? Number.parseInt(raw, 10) : DEFAULT_PORT;
  if (!Number.isInteger(port) || port < 1024 || port > 65535) {
    console.error(`[aerbim] Invalid AERBIM_MCP_PORT="${raw}", using ${DEFAULT_PORT}`);
    return DEFAULT_PORT;
  }
  return port;
}

const PORT = getPort();
// tools.json перечитывается на лету: процесс node живёт столько же, сколько сессия клиента,
// и без этого новые инструменты и параметры были бы видны только после перезапуска сессии.
const TOOLS_URL = new URL("./tools.json", import.meta.url);
let TOOLS = [];
let TOOLS_BY_NAME = new Map();
let toolsStamp = "";
let toolsHash = "";
let toolsLoadedAt = null;

/** Возвращает true, если набор инструментов изменился. Битый файл: остаётся прежний список, причина в stderr. */
function reloadTools(force = false) {
  try {
    const st = statSync(TOOLS_URL);
    const stamp = `${st.mtimeMs}:${st.size}`;
    if (!force && stamp === toolsStamp) return false;
    const text = readFileSync(TOOLS_URL, "utf8");
    const tools = JSON.parse(text).tools;
    if (!Array.isArray(tools) || tools.some((t) => !t || typeof t.name !== "string")) throw new Error("no tools array");
    toolsStamp = stamp;
    const hash = createHash("sha256").update(text).digest("hex").slice(0, 12);
    const changed = hash !== toolsHash;
    TOOLS = tools;
    TOOLS_BY_NAME = new Map(tools.map((tool) => [tool.name, tool]));
    toolsHash = hash;
    toolsLoadedAt = new Date().toISOString();
    if (changed) console.error(`[aerbim] tools.json loaded: ${tools.length} tools, hash ${hash}`);
    return changed;
  } catch (err) {
    console.error(`[aerbim] tools.json reload failed, keeping previous list (${TOOLS.length} tools): ${err.message || err}`);
    return false;
  }
}
reloadTools(true);

class RevitConnection {
  constructor(port) {
    this.tail = Promise.resolve();
    this.generation = 0;
    this.port = port;
    this.socket = null;
    this.connecting = null;
    this.pending = new Map();
  }

  async ensureConnected() {
    if (this.socket && this.socket.readyState === WebSocket.OPEN) return;
    if (this.connecting) return this.connecting;

    this.connecting = new Promise((resolve, reject) => {
      let token;
      try {
        const path = process.env.AERBIM_MCP_TOKEN_FILE ||
          join(process.env.LOCALAPPDATA || "", "AerBIM", "mcp", `token-${this.port}`);
        token = readFileSync(path, "utf8").trim();
        if (!token) throw new Error("empty file");
      } catch {
        reject(new Error("Токен MCP недоступен. Включите MCP в Revit или нажмите «Сброс MCP»."));
        return;
      }
      const socket = new WebSocket(`ws://localhost:${this.port}/`, { headers: { "X-AerBIM-Token": token } });
      const timer = setTimeout(() => {
        socket.terminate();
        reject(new Error(this.notReachableMessage()));
      }, CONNECT_TIMEOUT_MS);

      socket.on("open", () => {
        clearTimeout(timer);
        this.socket = socket;
        console.error(`[aerbim] Connected to Revit add-in on port ${this.port}`);
        resolve();
      });

      socket.on("unexpected-response", (_req, res) => {
        clearTimeout(timer);
        socket.terminate();
        const problem = res.statusCode === 401
          ? "Неверный токен Revit MCP (401). Перезапустите MCP-сервер или нажмите «Сброс MCP»."
          : res.statusCode === 409
            ? "Revit add-in has reached the limit of simultaneous MCP connections (409). Close unused Claude/Codex sessions or press 'Сброс MCP' in Revit and try again."
            : `Revit add-in rejected the connection (HTTP ${res.statusCode}).`;
        reject(new Error(problem));
      });

      socket.on("error", (err) => {
        clearTimeout(timer);
        reject(err.code === "ECONNREFUSED" ? new Error(this.notReachableMessage()) : err);
      });

      socket.on("message", (data) => this.onMessage(data));

      socket.on("close", () => {
        if (this.socket !== socket) return;
        this.socket = null;
        this.generation++;
        for (const [, entry] of this.pending) {
          clearTimeout(entry.timer);
          entry.finish();
          entry.reject(new Error("Connection to Revit closed before the command finished."));
        }
        this.pending.clear();
      });
    }).finally(() => {
      this.connecting = null;
    });

    return this.connecting;
  }

  notReachableMessage() {
    return `Revit add-in is not reachable on localhost:${this.port}. ` +
      "Open Revit, then press 'MCP' on the 'AerBIM Manager' tab so it shows 'вкл'.";
  }

  onMessage(data) {
    let message;
    try {
      message = JSON.parse(data.toString());
    } catch (err) {
      console.error("[aerbim] Bad JSON from Revit:", err);
      return;
    }
    const entry = this.pending.get(message.RequestId);
    if (!entry) return;
    this.pending.delete(message.RequestId);
    clearTimeout(entry.timer);
    entry.finish();
    if (entry.timedOut) {
      console.error(`[aerbim] '${entry.commandName}' finished in Revit after the client timeout (${message.Success ? "success" : "error"}).`);
      return;
    }
    if (message.Success) entry.resolve(message.Data);
    else entry.reject(new Error(message.Error || "Command failed in Revit."));
  }

  /**
   * Revit выполняет команды по одной (очередь ExternalEvent), поэтому и здесь они уходят по одной:
   * следующая отправляется, когда Revit ответил на предыдущую. Таймаут считается от отправки этой команды,
   * а не от момента вызова — короткая команда за журналом не получает ложный отказ.
   * Команда, не уложившаяся в таймаут, продолжает выполняться в Revit; следующие ждут её окончания.
   */
  send(commandName, parameters = {}, timeoutMs = COMMAND_TIMEOUT_MS) {
    const generation = this.generation;
    const run = this.tail.then(() => {
      if (generation !== this.generation) throw new Error("Команда отброшена: подключение к Revit закрыто.");
      return this.dispatch(commandName, parameters, timeoutMs);
    });
    this.tail = run.then((r) => r.done, () => {});
    return run.then((r) => r.result);
  }

  async dispatch(commandName, parameters, timeoutMs) {
    await this.ensureConnected();
    const requestId = randomUUID();
    let finish;
    const done = new Promise((r) => { finish = r; });
    const result = new Promise((resolve, reject) => {
      const entry = { resolve, reject, finish, commandName, timedOut: false, timer: null };
      entry.timer = setTimeout(() => {
        entry.timedOut = true; // ответ ещё придёт: запись остаётся, чтобы следующая команда дождалась его
        // но не дольше 10 минут после таймаута: Revit мог потерять ответ — очередь не должна встать навсегда
        setTimeout(() => entry.finish(), 10 * 60 * 1000);
        reject(new Error(`Revit did not answer '${commandName}' within ${timeoutMs / 1000} s. ` +
          "The command may still be running in Revit (or a modal dialog is open); further commands wait until it finishes. " +
          "Do not repeat a write command — check the model first."));
      }, timeoutMs);
      this.pending.set(requestId, entry);
      this.socket.send(JSON.stringify({ CommandName: commandName, Parameters: parameters, RequestId: requestId }));
    });
    return { result, done };
  }
}

const revit = new RevitConnection(PORT);
const server = new Server({ name: "aerbim-revit", version: "0.2.0" }, { capabilities: { tools: { listChanged: true } } });

server.setRequestHandler(ListToolsRequestSchema, async () => {
  reloadTools();
  return {
  tools: TOOLS.map(({ name, title, description, inputSchema, annotations }) => ({
    name, title, description, inputSchema, annotations,
  })),
  };
});

server.setRequestHandler(CallToolRequestSchema, async (request) => {
  reloadTools();
  const tool = TOOLS_BY_NAME.get(request.params.name);
  if (!tool) {
    return { isError: true, content: [{ type: "text", text: `Unknown tool: ${request.params.name}` }] };
  }
  try {
    const args = prepareArguments(tool, request.params.arguments);
    // Долгие инструменты задают свой лимит; пакет по видам получает его на каждый вид.
    let timeoutMs = tool.timeoutSeconds
      ? tool.timeoutSeconds * 1000 * Math.max(1, (Array.isArray(args.views) ? args.views.length : Array.isArray(args.toViews) ? args.toViews.length : 1))
      : COMMAND_TIMEOUT_MS;
    // Явный бюджет timeLimitSec больше лимита инструмента: ждём его плюс минуту на планирование и ответ,
    // иначе MCP бросает ожидание, а Revit продолжает работу.
    if (Number.isFinite(args.timeLimitSec) && args.timeLimitSec > 0)
      timeoutMs = Math.max(timeoutMs, (args.timeLimitSec + 60) * 1000);
    const data = await revit.send(tool.command || tool.name, args, timeoutMs);
    return { content: [{ type: "text", text: JSON.stringify(data, null, 2) }] };
  } catch (err) {
    return { isError: true, content: [{ type: "text", text: String(err.message || err) }] };
  }
});

await server.connect(new StdioServerTransport());

// Клиент узнаёт об изменении списка: перечитываем по событию файла (с дебаунсом) и шлём list_changed.
let reloadTimer = null;
function scheduleReload() {
  clearTimeout(reloadTimer);
  reloadTimer = setTimeout(async () => {
    if (!reloadTools()) return;
    try { await server.sendToolListChanged(); } catch (err) { console.error("[aerbim] list_changed not sent:", err.message || err); }
  }, 300);
}
try {
  watch(new URL(".", TOOLS_URL), { persistent: false }, (_event, file) => { if (!file || file === "tools.json") scheduleReload(); });
} catch (err) {
  console.error("[aerbim] tools.json watch unavailable:", err.message || err);
}
setInterval(scheduleReload, 30000).unref(); // запасной путь, если события файловой системы потерялись

console.error(`[aerbim] MCP server ready: ${TOOLS.length} tools (hash ${toolsHash}), Revit add-in port ${PORT}`);
